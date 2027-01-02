using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Retirement;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Trial and Apply run an operation's handler once each on two fresh scratches of one project, so a handler that gives
/// a new object a random guid or behaves nondeterministically fails determinism. Every registered operation kind is
/// covered here with zero exemptions, and a coverage guard fails if any new kind lacks a sample.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class OperationParityTests(
    PristineProjectFixture pristine,
    OperationParityTests.SharedParityFixture shared)
    : IClassFixture<OperationParityTests.SharedParityFixture>
{
    private const string NoSeedKey = "no-seed";
    private const string CategoriesSeedKey = "categories";

    /// <summary>Seeds a project and builds operations once for both scratch copies.</summary>
    private sealed record Sample(
        IReadOnlyList<string> Kinds, Func<LcmCache, Guid> Seed, Func<LcmCache, Guid, OperationEnvelope[]> Operations,
        string? SeedKey = null)
    {
        public Sample(string kind, Func<LcmCache, Guid> seed, Func<LcmCache, Guid, OperationEnvelope[]> operations,
            string? seedKey = null)
            : this([kind], seed, operations, seedKey) { }
    }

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

    private static Guid SeedCategories(LcmCache cache) => InUnitOfWork(cache, () => EnsureCategories(cache));

    private static Guid EnsureCategories(LcmCache cache)
    {
        var list = cache.LangProject.PartsOfSpeechOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
        foreach (var name in new[] { "Noun", "Verb" })
        {
            var category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), list);
            category.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
        }
        cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
        return cache.LangProject.MorphologicalDataOA.Guid;
    }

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

    private static string GeneratedOwnerSeedKey(string kind, FieldWriteCapability write, string childClass)
    {
        if (kind == CmPossibilityListPossibilitiesOperationKinds.Create)
            return childClass switch
            {
                "CmPossibility" => "poss:CmPossibility",
                "PhPhonRuleFeat" => "poss:PhPhonRuleFeat",
                _ => "poss:default",
            };
        var ownerClass = write.OwnerClass ?? write.DeclaringClass;
        if (ownerClass == "PhTerminalUnit") ownerClass = "PhPhoneme";
        return "owner:" + ownerClass;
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
        },
        GeneratedOwnerSeedKey(kind, write, childClass));

    private static Sample SimpleOwnerCreateSample(string kind, string ownerClass) => new(
        kind,
        cache => InUnitOfWork(cache, () => OwningFieldCapabilityTests.MakeOwner(cache, ownerClass).Guid),
        (cache, ownerGuid) => [Op(kind, CanonicalId.FromGuid(ownerGuid), CanonicalId.Mint(), new { })],
        "owner:" + ownerClass);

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

    private static Sample TextTagSample() => new(
        LangProjectTextsTagOperationKinds.Add,
        cache => InUnitOfWork(cache, () =>
        {
            var lists = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>();
            cache.LangProject.GenreListOA ??= lists.Create();
            cache.LangProject.TextMarkupTagsOA ??= lists.Create();
            var genre = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>()
                .Create(MotifGenre.Id, cache.LangProject.GenreListOA);
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create(Guid.NewGuid());
            text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create(Guid.NewGuid());
            text.GenresRC.Add(genre);
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(Guid.NewGuid());
            text.ContentsOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("kala", cache.DefaultVernWs);
            SIL.LCModel.DomainServices.ParagraphParser.ParseParagraph(paragraph);
            return text.Guid;
        }),
        (cache, textGuid) =>
        {
            var text = (IText)cache.ServiceLocator.ObjectRepository.GetObject(textGuid);
            var segment = ((IStTxtPara)text.ContentsOA.ParagraphsOS[0]).SegmentsOS[0];
            return [Op(LangProjectTextsTagOperationKinds.Add, CanonicalId.FromGuid(textGuid), after: new
            {
                tags = new[]
                {
                    new
                    {
                        id = CanonicalId.Mint().Value, segment = CanonicalId.FromGuid(segment.Guid).Value,
                        wordform = Id(segment.AnalysesRS[0].Wordform).Value, occurrence = 0, tag = "right-reading",
                    },
                },
            })];
        });

    private static Sample TextGenreSample() => new(
        LangProjectTextsGenreOperationKinds.Restore,
        cache => InUnitOfWork(cache, () =>
        {
            cache.LangProject.GenreListOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var id = MotifTextComposer.TextIdentity("Source", 1).ToGuid();
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create(id);
            text.Name.set_String(cache.DefaultAnalWs, MotifGenre.DecisionsTitle("Source", 1));
            return text.Guid;
        }),
        (_, textGuid) => [Op(LangProjectTextsGenreOperationKinds.Restore, CanonicalId.FromGuid(textGuid), after: new { })]);

    private static Sample TextNameSample() => new(
        LangProjectTextsNameOperationKinds.Set,
        cache => InUnitOfWork(cache, () =>
        {
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            text.Name.set_String(cache.DefaultAnalWs, "Old Title");
            return text.Guid;
        }),
        (cache, textGuid) => [Op(LangProjectTextsNameOperationKinds.Set, CanonicalId.FromGuid(textGuid),
            after: new { ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs), title = "New Title", abbreviation = "NT" })]);

    private static ILexRefType EnsureLexRefType(LcmCache cache, LexRefTypeTags.MappingTypes mappingType, string name)
    {
        var list = cache.LangProject.LexDbOA.ReferencesOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
        var type = cache.ServiceLocator.GetInstance<ILexRefTypeFactory>().Create();
        list.PossibilitiesOS.Add(type);
        type.MappingType = (int)mappingType;
        type.Name.set_String(cache.DefaultAnalWs, name);
        return type;
    }

    private static Sample LexicalRelationCreateSample() => new(
        LexicalRelationOperationKinds.Create,
        cache => InUnitOfWork(cache, () =>
        {
            EnsureLexRefType(cache, LexRefTypeTags.MappingTypes.kmtEntryOrSenseCollection, "Synonym");
            CreateEntry(cache, form: "big");
            CreateEntry(cache, form: "large");
            return cache.LangProject.LexDbOA.ReferencesOA.PossibilitiesOS.OfType<ILexRefType>().First().Guid;
        }),
        (cache, typeGuid) =>
        {
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().OrderBy(e => e.Guid).Take(2).ToArray();
            return [Op(LexicalRelationOperationKinds.Create, CanonicalId.FromGuid(typeGuid), CanonicalId.Mint(),
                after: new { targets = new[] { CanonicalId.FromGuid(entries[0].Guid).Value, CanonicalId.FromGuid(entries[1].Guid).Value } })];
        });

    private static Sample LexicalRelationDeleteSample() => new(
        LexicalRelationOperationKinds.Delete,
        cache => InUnitOfWork(cache, () =>
        {
            var type = EnsureLexRefType(cache, LexRefTypeTags.MappingTypes.kmtEntryPair, "Antonym");
            var a = CreateEntry(cache, form: "hot");
            var b = CreateEntry(cache, form: "cold");
            var relation = cache.ServiceLocator.GetInstance<ILexReferenceFactory>().Create();
            type.MembersOC.Add(relation);
            relation.TargetsRS.Add(a);
            relation.TargetsRS.Add(b);
            return relation.Guid;
        }),
        (cache, relationGuid) =>
        {
            var relation = (ILexReference)cache.ServiceLocator.GetObject(relationGuid);
            var expectedTargets = relation.TargetsRS.Select(item => CanonicalId.FromGuid(item.Guid).Value).ToArray();
            return [Op(LexicalRelationOperationKinds.Delete, CanonicalId.FromGuid(relationGuid),
                after: new { expectedTargets })];
        });

    private static Sample LexicalRelationRemoveLinkSample() => new(
        LexicalRelationOperationKinds.RemoveLink,
        cache => InUnitOfWork(cache, () =>
        {
            var type = EnsureLexRefType(cache, LexRefTypeTags.MappingTypes.kmtEntryCollection, "Compare");
            var a = CreateEntry(cache, form: "red");
            var b = CreateEntry(cache, form: "blue");
            var c = CreateEntry(cache, form: "green");
            var relation = cache.ServiceLocator.GetInstance<ILexReferenceFactory>().Create();
            type.MembersOC.Add(relation);
            relation.TargetsRS.Add(a);
            relation.TargetsRS.Add(b);
            relation.TargetsRS.Add(c);
            return relation.Guid;
        }),
        (cache, relationGuid) =>
        {
            var relation = (ILexReference)cache.ServiceLocator.GetObject(relationGuid);
            var expectedTargets = relation.TargetsRS.Select(item => CanonicalId.FromGuid(item.Guid).Value).ToArray();
            return [Op(LexicalRelationOperationKinds.RemoveLink, CanonicalId.FromGuid(relationGuid),
                after: new { remove = expectedTargets[2], expectedTargets })];
        });

    private static Sample TextDeleteSample() => new(
        LangProjectTextsDeleteOperationKinds.Delete,
        cache => InUnitOfWork(cache, () =>
        {
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            text.Name.set_String(cache.DefaultAnalWs, "Story");
            text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            text.ContentsOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("kala.", cache.DefaultVernWs);
            return text.Guid;
        }),
        (_, textGuid) => [Op(LangProjectTextsDeleteOperationKinds.Delete, CanonicalId.FromGuid(textGuid), after: new { })]);

    private static Sample TextAppendSample() => new(
        LangProjectTextsAppendOperationKinds.Append,
        cache => InUnitOfWork(cache, () =>
        {
            cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
            var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create(Guid.NewGuid());
            text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create(Guid.NewGuid());
            return text.Guid;
        }),
        (cache, textGuid) =>
        {
            var word = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(item => item.Form.get_String(cache.DefaultVernWs).Text == "kala");
            return [Op(LangProjectTextsAppendOperationKinds.Append, CanonicalId.FromGuid(textGuid), after: new
            {
                analysisWs = AnalWs(cache),
                paragraphs = new[]
                {
                    new
                    {
                        id = CanonicalId.Mint().Value, ws = VernWs(cache), text = "kala.",
                        segments = new[]
                        {
                            new
                            {
                                id = CanonicalId.Mint().Value, beginOffset = 0, words = new[] { Id(word).Value },
                                freeTranslation = "fish",
                                notes = new[] { new { id = CanonicalId.Mint().Value, text = "note" } },
                            },
                        },
                    },
                },
            })];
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
        ],
        custom ? null : NoSeedKey);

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
        Add(LangProjectTextsAppendOperationKinds.Append, TextAppendSample());
        Add(LangProjectTextsTagOperationKinds.Add, TextTagSample());
        Add(LangProjectTextsGenreOperationKinds.Restore, TextGenreSample());
        Add(LangProjectTextsNameOperationKinds.Set, TextNameSample());
        Add(LexicalRelationOperationKinds.Create, LexicalRelationCreateSample());
        Add(LexicalRelationOperationKinds.Delete, LexicalRelationDeleteSample());
        Add(LexicalRelationOperationKinds.RemoveLink, LexicalRelationRemoveLinkSample());
        Add(LangProjectTextsDeleteOperationKinds.Delete, TextDeleteSample());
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
        var removedAgent = CanonicalId.Mint();
        Add(WfiAnalysisAgentEvaluationOperationKinds.Remove, new(WfiAnalysisAgentEvaluationOperationKinds.Remove,
            cache => InUnitOfWork(cache, () =>
            {
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                var agent = cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create(removedAgent.ToGuid());
                cache.LangProject.AnalyzingAgentsOC.Add(agent);
                agent.Human = false;
                agent.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("motif-test-agent", cache.DefaultAnalWs));
                agent.Version = "1.0";
                agent.SetEvaluation(analysis, Opinions.approves);
                return analysis.Guid;
            }),
            (_, analysisGuid) => [Op(WfiAnalysisAgentEvaluationOperationKinds.Remove, CanonicalId.FromGuid(analysisGuid),
                after: new
                {
                    agent = new { id = removedAgent.Value, name = "motif-test-agent", version = "1.0" },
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
        AddRemainingDeterminismSamples(samples, Add);

        return samples;
    }

    private static void AddRemainingDeterminismSamples(
        Dictionary<string, Sample> samples, Action<string, Sample> add)
    {
        AddHandWrittenAndCustomSamples(add);
        AddGeneratedFieldEditSamples(samples, add);
    }

    private static void AddHandWrittenAndCustomSamples(Action<string, Sample> add)
    {
        add(AnswerOperationKinds.Record, new(AnswerOperationKinds.Record, NoSeed, (cache, _) =>
            [Op(AnswerOperationKinds.Record, Id(cache.LangProject),
                after: new { word = "kala", decision = "approve", by = "person", rationale = "valid" })]));
        add(DecisionEvidenceOperationKinds.Record, new(DecisionEvidenceOperationKinds.Record,
            cache => InUnitOfWork(cache, () => cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs)).Guid),
            (_, wordGuid) => [new OperationEnvelope(CanonicalId.Mint(), DecisionEvidenceOperationKinds.Record,
                target: CanonicalId.FromGuid(wordGuid), after: JsonSerializer.SerializeToElement(new { }),
                provenance:
                [
                    DecisionEvidence.Create("valid-attested",
                        [new DecisionEvidenceSource("corpus", "Corpus", "1")], null, null).ToProvenanceEntry(),
                ])]));

        add(WfiAnalysisOperationKinds.AddRefEvaluations, new(WfiAnalysisOperationKinds.AddRefEvaluations,
            cache => InUnitOfWork(cache, () =>
            {
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                return analysis.Guid;
            }),
            (_, id) => [Op(WfiAnalysisOperationKinds.AddRefEvaluations, CanonicalId.FromGuid(id),
                after: new { member = HumanEvaluationPayload.Approves })]));
        add(WfiAnalysisOperationKinds.RemoveRefEvaluations, new(WfiAnalysisOperationKinds.RemoveRefEvaluations,
            cache => InUnitOfWork(cache, () =>
            {
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
                return analysis.Guid;
            }),
            (_, id) => [Op(WfiAnalysisOperationKinds.RemoveRefEvaluations, CanonicalId.FromGuid(id),
                after: new { member = HumanEvaluationPayload.Approves })]));
        add(WfiAnalysisOperationKinds.DeleteAnalysis, new(WfiAnalysisOperationKinds.DeleteAnalysis,
            cache => InUnitOfWork(cache, () =>
            {
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                return analysis.Guid;
            }),
            (_, id) => [Op(WfiAnalysisOperationKinds.DeleteAnalysis, CanonicalId.FromGuid(id), after: new { })]));
        add(WfiWordformFormOperationKinds.SetForm, new(WfiWordformFormOperationKinds.SetForm,
            cache => InUnitOfWork(cache, () => cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("kala", cache.DefaultVernWs)).Guid),
            (cache, id) => [Op(WfiWordformFormOperationKinds.SetForm, CanonicalId.FromGuid(id),
                after: new { ws = VernWs(cache), text = "kalab" })]));

        add(AllomorphRetargetOperationKinds.SetBundleMorph, new(AllomorphRetargetOperationKinds.SetBundleMorph,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa", affix: true);
                var alt = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alt);
                alt.Form.set_String(cache.DefaultVernWs, "pa2");
                alt.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("pa", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = alt;
                return bundle.Guid;
            }),
            (cache, bundleGuid) =>
            {
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleRepository>().GetObject(bundleGuid);
                var retired = Id(bundle.MorphRA);
                var entry = (ILexEntry)bundle.MorphRA.Owner;
                var replacement = Id(entry.LexemeFormOA);
                return [Op(AllomorphRetargetOperationKinds.SetBundleMorph, CanonicalId.FromGuid(bundleGuid), after: new
                {
                    retiredForms = new[] { retired.Value },
                    censusDigest = "sha256:" + new string('1', 64),
                    retiredForm = retired.Value,
                    replacement = replacement.Value,
                })];
            }));
        add(MsaReferenceRetargetOperationKinds.SetBundleMsa, new(MsaReferenceRetargetOperationKinds.SetBundleMsa,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa", affix: true);
                entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create());
                entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create());
                var word = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("pa", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                word.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                return bundle.Guid;
            }),
            (cache, bundleGuid) =>
            {
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleRepository>().GetObject(bundleGuid);
                var entry = (ILexEntry)bundle.MsaRA.Owner;
                var to = entry.MorphoSyntaxAnalysesOC.First(m => m.Guid != bundle.MsaRA.Guid);
                return [Op(MsaReferenceRetargetOperationKinds.SetBundleMsa, CanonicalId.FromGuid(bundleGuid),
                    after: new { from = Id(bundle.MsaRA).Value, to = Id(to).Value })];
            }));

        add(AllomorphRetargetOperationKinds.RetargetAdhocReferences, new(AllomorphRetargetOperationKinds.RetargetAdhocReferences,
            cache => InUnitOfWork(cache, () =>
            {
                cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
                var entry = CreateEntry(cache, form: "pa", affix: true);
                var alt = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alt);
                alt.Form.set_String(cache.DefaultVernWs, "pa");
                alt.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohib);
                prohib.FirstAllomorphRA = alt;
                return prohib.Guid;
            }),
            (cache, prohibGuid) =>
            {
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibRepository>().GetObject(prohibGuid);
                var retired = Id(prohib.FirstAllomorphRA);
                var replacement = Id(((ILexEntry)prohib.FirstAllomorphRA.Owner).LexemeFormOA);
                return [Op(AllomorphRetargetOperationKinds.RetargetAdhocReferences, CanonicalId.FromGuid(prohibGuid), after: new
                {
                    retiredForms = new[] { retired.Value },
                    censusDigest = "sha256:" + new string('1', 64),
                    fields = new[]
                    {
                        new { field = "FirstAllomorph", before = new[] { retired.Value }, after = new[] { replacement.Value } },
                    },
                })];
            }));
        add(MsaReferenceRetargetOperationKinds.RetargetProhibitionMorphemes, new(MsaReferenceRetargetOperationKinds.RetargetProhibitionMorphemes,
            cache => InUnitOfWork(cache, () =>
            {
                cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
                var entry = CreateEntry(cache, form: "pa", withMsa: true);
                entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create());
                var prohib = cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohib);
                prohib.FirstMorphemeRA = entry.MorphoSyntaxAnalysesOC.First();
                return prohib.Guid;
            }),
            (cache, prohibGuid) =>
            {
                var prohib = cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibRepository>().GetObject(prohibGuid);
                var entry = (ILexEntry)prohib.FirstMorphemeRA.Owner;
                var to = entry.MorphoSyntaxAnalysesOC.First(m => m.Guid != prohib.FirstMorphemeRA.Guid);
                return [Op(MsaReferenceRetargetOperationKinds.RetargetProhibitionMorphemes, CanonicalId.FromGuid(prohibGuid),
                    after: new { from = Id(prohib.FirstMorphemeRA).Value, to = Id(to).Value })];
            }));

        add(AdhocReferenceOperationKinds.Edit, new(AdhocReferenceOperationKinds.Edit,
            cache => InUnitOfWork(cache, () =>
            {
                cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
                var entry = CreateEntry(cache, form: "pa");
                var alt = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alt);
                alt.Form.set_String(cache.DefaultVernWs, "pa2");
                alt.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohib);
                prohib.FirstAllomorphRA = alt;
                return prohib.Guid;
            }),
            (cache, prohibGuid) =>
            {
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibRepository>().GetObject(prohibGuid);
                var entry = (ILexEntry)prohib.FirstAllomorphRA.Owner;
                var expected = AdhocReferenceState.Read(prohib);
                var desired = expected with { First = Id(entry.LexemeFormOA) };
                return [Op(AdhocReferenceOperationKinds.Edit, CanonicalId.FromGuid(prohibGuid),
                    after: new { expected = expected.Wire(), references = desired.Wire() })];
            }));
        add(AdhocReferenceOperationKinds.Delete, new(AdhocReferenceOperationKinds.Delete,
            cache => InUnitOfWork(cache, () =>
            {
                cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohib);
                return prohib.Guid;
            }),
            (cache, id) =>
            {
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibRepository>().GetObject(id);
                return [Op(AdhocReferenceOperationKinds.Delete, CanonicalId.FromGuid(id), after: new
                {
                    expected = AdhocReferenceState.Read(prohib).Wire(),
                    graphDigest = OwnedGraphGuard.Digest(cache, prohib),
                })];
            }));
        add(MoAdhocProhibAdjacencyOperationKinds.SetAdjacency, new(MoAdhocProhibAdjacencyOperationKinds.SetAdjacency,
            cache => InUnitOfWork(cache, () =>
            {
                cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
                var prohib = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
                cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohib);
                return prohib.Guid;
            }),
            (_, id) => [Op(MoAdhocProhibAdjacencyOperationKinds.SetAdjacency, CanonicalId.FromGuid(id),
                after: new { value = 2 })]));

        add(EditMorphTypeOperationKinds.Set, new(EditMorphTypeOperationKinds.Set,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "ka").LexemeFormOA.Guid),
            (_, formGuid) =>
            {
                var stem = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
                var boundStem = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphBoundStem).Value;
                return [Op(EditMorphTypeOperationKinds.Set, CanonicalId.FromGuid(formGuid),
                    after: new { morphType = boundStem, expectedMorphType = stem })];
            }));
        add(CliticAttachmentOperationKinds.Set, new(CliticAttachmentOperationKinds.Set,
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var entry = CreateEntry(cache, form: "clitic", withMsa: true);
                entry.LexemeFormOA.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                    .GetObject(MoMorphTypeTags.kguidMorphClitic);
                return entry.MorphoSyntaxAnalysesOC.First().Guid;
            }),
            (cache, msaGuid) => [Op(CliticAttachmentOperationKinds.Set, CanonicalId.FromGuid(msaGuid),
                after: new { expectedCategories = Array.Empty<string>(), categories = new[] { Categories(cache)[0] } })]));

        add(MoInflClassMoveOperationKinds.MoveToOwner, new(MoInflClassMoveOperationKinds.MoveToOwner,
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var pos = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().First();
                var parent = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
                var child = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
                pos.InflectionClassesOC.Add(parent);
                pos.InflectionClassesOC.Add(child);
                return child.Guid;
            }),
            (cache, childGuid) =>
            {
                var child = cache.ServiceLocator.GetInstance<IMoInflClassRepository>().GetObject(childGuid);
                var pos = (IPartOfSpeech)child.Owner;
                var target = pos.InflectionClassesOC.First(c => c.Guid != childGuid);
                return [Op(MoInflClassMoveOperationKinds.MoveToOwner, CanonicalId.FromGuid(childGuid), after: new
                {
                    fromOwner = Id(pos).Value, fromIsCategory = true,
                    toOwner = Id(target).Value, toIsCategory = false,
                })];
            }));
        add(PartOfSpeechMoveOperationKinds.MoveToOwner, new(PartOfSpeechMoveOperationKinds.MoveToOwner,
            SeedCategories,
            (cache, _) =>
            {
                var list = cache.LangProject.PartsOfSpeechOA;
                var first = list.PossibilitiesOS[0];
                var second = list.PossibilitiesOS[1];
                return [Op(PartOfSpeechMoveOperationKinds.MoveToOwner, Id(second), after: new
                {
                    fromOwner = Id(list).Value, fromIsList = true,
                    toOwner = Id(first).Value, toIsList = false,
                })];
            }));
        add(MoStemNameMoveOperationKinds.MoveToOwner, new(MoStemNameMoveOperationKinds.MoveToOwner,
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var list = cache.LangProject.PartsOfSpeechOA;
                var target = list.PossibilitiesOS.OfType<IPartOfSpeech>().First();
                var source = list.PossibilitiesOS.OfType<IPartOfSpeech>().Skip(1).First();
                var stemName = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
                source.StemNamesOC.Add(stemName);
                stemName.Name.set_String(cache.DefaultAnalWs, "POSS");
                return stemName.Guid;
            }),
            (cache, stemNameGuid) =>
            {
                var stemName = cache.ServiceLocator.GetInstance<IMoStemNameRepository>().GetObject(stemNameGuid);
                var source = (IPartOfSpeech)stemName.Owner;
                var target = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>()
                    .First(pos => pos.Guid != source.Guid);
                return [Op(MoStemNameMoveOperationKinds.MoveToOwner, CanonicalId.FromGuid(stemNameGuid), after: new
                {
                    fromOwner = Id(source).Value,
                    toOwner = Id(target).Value,
                    expectedName = "POSS",
                })];
            }));

        add(LexEntryInflTypeOperationKinds.Create, new(LexEntryInflTypeOperationKinds.Create,
            cache => InUnitOfWork(cache, () =>
            {
                cache.LangProject.LexDbOA.VariantEntryTypesOA ??=
                    cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                return cache.LangProject.LexDbOA.VariantEntryTypesOA.Guid;
            }),
            (_, listGuid) =>
                [Op(LexEntryInflTypeOperationKinds.Create, CanonicalId.FromGuid(listGuid),
                    entity: CanonicalId.FromGuid(Guid.Parse("00000000-0000-4000-8000-000000002212")),
                    after: new { })]));

        add(LexEntryInflTypeOperationKinds.CreateInflFeats, new(LexEntryInflTypeOperationKinds.CreateInflFeats,
            cache => InUnitOfWork(cache, () =>
            {
                var list = cache.LangProject.LexDbOA.VariantEntryTypesOA ??=
                    cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                var inflType = cache.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>().Create();
                list.PossibilitiesOS.Add(inflType);
                return inflType.Guid;
            }),
            (_, inflTypeGuid) =>
                [Op(LexEntryInflTypeOperationKinds.CreateInflFeats, CanonicalId.FromGuid(inflTypeGuid),
                    entity: CanonicalId.FromGuid(Guid.Parse("00000000-0000-4000-8000-000000002213")),
                    after: new { })]));

        add(LexEntryInflTypeOperationKinds.DeleteInflFeats, new(LexEntryInflTypeOperationKinds.DeleteInflFeats,
            cache => InUnitOfWork(cache, () =>
            {
                var list = cache.LangProject.LexDbOA.VariantEntryTypesOA ??=
                    cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                var inflType = cache.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>().Create();
                list.PossibilitiesOS.Add(inflType);
                inflType.InflFeatsOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
                return inflType.Guid;
            }),
            (_, inflTypeGuid) =>
                [Op(LexEntryInflTypeOperationKinds.DeleteInflFeats, CanonicalId.FromGuid(inflTypeGuid),
                    after: new { })]));

        add(MoInsertPhonesReplaceOperationKinds.ReplaceRefContent, new(MoInsertPhonesReplaceOperationKinds.ReplaceRefContent,
            cache => InUnitOfWork(cache, () =>
            {
                var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault() ??
                    Attach(cache, cache.LangProject.PhonologicalDataOA, "PhonemeSets", "PhPhonemeSet");
                var p1 = (IPhPhoneme)Attach(cache, set, "Phonemes", "PhPhoneme");
                Attach(cache, set, "Phonemes", "PhPhoneme");
                var process = (IMoAffixProcess)OwningFieldCapabilityTests.MakeOwner(cache, "MoAffixProcess");
                var step = cache.ServiceLocator.GetInstance<IMoInsertPhonesFactory>().Create();
                process.OutputOS.Add(step);
                step.ContentRS.Add(p1);
                return step.Guid;
            }),
            (cache, stepGuid) =>
            {
                var step = cache.ServiceLocator.GetInstance<IMoInsertPhonesRepository>().GetObject(stepGuid);
                var current = step.ContentRS[0];
                var replacement = ((IPhPhonemeSet)current.Owner).PhonemesOC.First(p => p.Guid != current.Guid);
                return [Op(MoInsertPhonesReplaceOperationKinds.ReplaceRefContent, CanonicalId.FromGuid(stepGuid),
                    after: new { member = Id(current).Value, with = Id(replacement).Value })];
            }));

        add(PhIterationContextBoundsOperationKinds.SetBounds, new(PhIterationContextBoundsOperationKinds.SetBounds,
            cache => InUnitOfWork(cache, () => Attach(cache, cache.LangProject.PhonologicalDataOA, "Contexts", "PhIterationContext").Guid),
            (_, id) => [Op(PhIterationContextBoundsOperationKinds.SetBounds, CanonicalId.FromGuid(id),
                after: new { minimum = 1, maximum = 2 })]));

        add("moMorphData-handwritten-settings", new(
            [
                MoMorphDataActiveParserOperationKinds.Set,
                MoMorphDataAffixMaxAppsOperationKinds.Set,
                MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetInflect,
                MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetDerive,
                MoMorphDataNoDefaultCompoundingOperationKinds.Set,
                MoMorphDataNotOnCliticsOperationKinds.Set,
                MoMorphDataMaxRootsOperationKinds.Set,
                MoMorphDataDelReappsOperationKinds.Set,
                MoMorphDataCompoundRuleMaxAppsOperationKinds.Set,
            ],
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var entry = CreateEntry(cache, form: "a", affix: true);
                var msa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                var rule = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
                cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
                return cache.LangProject.MorphologicalDataOA.Guid;
            }),
            (cache, morphGuid) =>
            {
                var morphId = CanonicalId.FromGuid(morphGuid);
                var msa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaRepository>().AllInstances().First();
                var rule = cache.ServiceLocator.GetInstance<IMoCompoundRuleRepository>().AllInstances().First();
                return
                [
                    Op(MoMorphDataActiveParserOperationKinds.Set, morphId, after: new { value = ActiveParserParameters.HermitCrab }),
                    Op(MoMorphDataAffixMaxAppsOperationKinds.Set, morphId, after: new { msa = Id(msa).Value, maxApps = 2 }),
                    Op(MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetInflect, morphId, after: new { rule = Id(rule).Value, value = true }),
                    Op(MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetDerive, morphId, after: new { rule = Id(rule).Value, value = true }),
                    Op(MoMorphDataNoDefaultCompoundingOperationKinds.Set, morphId, after: new { value = true }),
                    Op(MoMorphDataNotOnCliticsOperationKinds.Set, morphId, after: new { value = false }),
                    Op(MoMorphDataMaxRootsOperationKinds.Set, morphId, after: new { value = 3 }),
                    Op(MoMorphDataDelReappsOperationKinds.Set, morphId, after: new { value = 2 }),
                    Op(MoMorphDataCompoundRuleMaxAppsOperationKinds.Set, morphId, after: new { rule = Id(rule).Value, maxApps = 2 }),
                ];
            }));

        add("catalog-source-id", new(
            [
                CatalogSourceIdOperationKinds.Set,
                CatalogSourceIdOperationKinds.Clear,
            ],
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var pos = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0];
                var feat = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
                (cache.LangProject.MsFeatureSystemOA ??= cache.ServiceLocator.GetInstance<IFsFeatureSystemFactory>().Create()).FeaturesOC.Add(feat);
                feat.CatalogSourceId = "fOld";
                return pos.Guid;
            }),
            (cache, posGuid) =>
            {
                var feat = cache.LangProject.MsFeatureSystemOA.FeaturesOC.First();
                return
                [
                    Op(CatalogSourceIdOperationKinds.Set, CanonicalId.FromGuid(posGuid), after: new { value = "Noun" }),
                    Op(CatalogSourceIdOperationKinds.Clear, Id(feat), after: new { }),
                ];
            }));

        add("text-occurrence-analysis", new(
            [
                TextOccurrenceAnalysisOperationKinds.Set,
            ],
            cache => InUnitOfWork(cache, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
                wordform.Form.VernacularDefaultWritingSystem =
                    TsStringUtils.MakeString("kala", cache.DefaultVernWs);
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
                var stText = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
                text.ContentsOA = stText;
                var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                stText.ParagraphsOS.Add(para);
                para.Contents = TsStringUtils.MakeString("kala", cache.DefaultVernWs);
                var segment = cache.ServiceLocator.GetInstance<ISegmentFactory>().Create(para, 0, cache, Guid.NewGuid());
                segment.AnalysesRS.Add(wordform);
                return segment.Guid;
            }),
            (cache, segGuid) =>
            {
                var segment = cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(segGuid);
                var wordform = segment.AnalysesRS[0].Wordform;
                var analysis = wordform.AnalysesOC.First();
                return
                [
                    Op(TextOccurrenceAnalysisOperationKinds.Set, CanonicalId.FromGuid(segGuid),
                        after: new { index = 0, analysis = Id(analysis).Value, wordform = Id(wordform).Value }),
                ];
            }));

        add("wfi-morph-bundle-sense", new(
            [
                WfiMorphBundleSenseOperationKinds.Set,
            ],
            cache => InUnitOfWork(cache, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                return bundle.Guid;
            }),
            (cache, bundleGuid) =>
            {
                var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().AllInstances().First();
                return
                [
                    Op(WfiMorphBundleSenseOperationKinds.Set, CanonicalId.FromGuid(bundleGuid),
                        after: new { sense = Id(sense).Value }),
                ];
            }));

        add("handwritten-grammar-deletes", new(
            [
                FsFeatStrucFeatureSpecsOperationKinds.DeleteFeatureSpecs,
                AffixProcessMemberDeleteOperationKinds.DeleteInput,
                AffixProcessMemberDeleteOperationKinds.DeleteOutput,
                CompoundRuleDeleteOperationKinds.Delete,
                MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures,
                StemNameDeleteOperationKinds.DeleteRegions,
                AffixSlotDeleteOperationKinds.DeleteAffixSlots,
                AffixTemplateDeleteOperationKinds.DeleteAffixTemplates,
                UnusedObjectDeleteOperationKinds.DeleteInflectionClass,
                StemNameDeleteOperationKinds.DeleteStemNames,
                AffixProcessMemberDeleteOperationKinds.DeleteContext,
                UnusedObjectDeleteOperationKinds.DeleteEnvironment,
                UnusedObjectDeleteOperationKinds.DeleteNaturalClass,
                PhonologicalRuleDeleteOperationKinds.DeletePhonRules,
                BoundaryMarkerDeleteOperationKinds.DeleteBoundaryMarkers,
                PhonemeDeleteOperationKinds.DeletePhonemes,
                PhonologicalRuleDeleteOperationKinds.CollectUnusedFeatConstraints,
                PhonologicalRuleDeleteOperationKinds.DeleteRightHandSides,
                PhonologicalRuleDeleteOperationKinds.DeleteContexts,
                PhonemeDeleteOperationKinds.DeleteCodes,
                UnusedObjectDeleteOperationKinds.DeleteExceptionFeature,
            ],
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var pos = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().First();
                var msa = (IMoStemMsa)OwningFieldCapabilityTests.MakeOwner(cache, "MoStemMsa");
                var fs = (IFsFeatStruc)Attach(cache, msa, "MsFeatures", "FsFeatStruc");
                Attach(cache, fs, "FeatureSpecs", "FsClosedValue");
                var msaForDelete = (IMoStemMsa)OwningFieldCapabilityTests.MakeOwner(cache, "MoStemMsa");
                Attach(cache, msaForDelete, "MsFeatures", "FsFeatStruc");
                var process = (IMoAffixProcess)OwningFieldCapabilityTests.MakeOwner(cache, "MoAffixProcess");
                Attach(cache, process, "Input", "PhSimpleContextSeg");
                Attach(cache, process, "Output", "MoCopyFromInput");
                cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create());
                var stemName = (IMoStemName)OwningFieldCapabilityTests.MakeOwner(cache, "MoStemName");
                stemName.Name.set_String(cache.DefaultAnalWs, "stem-a");
                while (stemName.RegionsOC.Count < 2) Attach(cache, stemName, "Regions", "FsFeatStruc");
                var stemNameToDelete = (IMoStemName)OwningFieldCapabilityTests.MakeOwner(cache, "MoStemName");
                stemNameToDelete.Name.set_String(cache.DefaultAnalWs, "stem-b");
                Attach(cache, pos, "AffixSlots", "MoInflAffixSlot");
                Attach(cache, pos, "AffixTemplates", "MoInflAffixTemplate");
                Attach(cache, pos, "InflectionClasses", "MoInflClass");
                var ph = cache.LangProject.PhonologicalDataOA;
                Attach(cache, ph, "Contexts", "PhSimpleContextSeg");
                Attach(cache, ph, "Environments", "PhEnvironment");
                Attach(cache, ph, "NaturalClasses", "PhNCSegments");
                var ruleToDelete = (IPhRegularRule)OwningFieldCapabilityTests.MakeOwner(cache, "PhRegularRule");
                var ruleForRhs = (IPhRegularRule)OwningFieldCapabilityTests.MakeOwner(cache, "PhRegularRule");
                Attach(cache, ruleForRhs, "RightHandSides", "PhSegRuleRHS");
                var ruleForCtx = (IPhRegularRule)OwningFieldCapabilityTests.MakeOwner(cache, "PhRegularRule");
                Attach(cache, ruleForCtx, "StrucDesc", "PhSimpleContextSeg");
                Attach(cache, ph, "FeatConstraints", "PhFeatureConstraint");
                var set = ph.PhonemeSetsOS.FirstOrDefault() ?? Attach(cache, ph, "PhonemeSets", "PhPhonemeSet");
                var standard = ((IPhPhonemeSet)set).BoundaryMarkersOC.SingleOrDefault(m => m.Guid == LangProjectTags.kguidPhRuleWordBdry);
                if (standard is null)
                {
                    standard = cache.ServiceLocator.GetInstance<IPhBdryMarkerFactory>().Create(LangProjectTags.kguidPhRuleWordBdry);
                    ((IPhPhonemeSet)set).BoundaryMarkersOC.Add(standard);
                }
                if (standard.CodesOS.Count == 0)
                {
                    var stdCode = (IPhCode)Attach(cache, standard, "Codes", "PhCode");
                    stdCode.Representation.set_String(cache.DefaultVernWs, "#");
                }
                var dupBdry = (IPhBdryMarker)Attach(cache, set, "BoundaryMarkers", "PhBdryMarker");
                var dupCode = (IPhCode)Attach(cache, dupBdry, "Codes", "PhCode");
                dupCode.Representation.set_String(cache.DefaultVernWs, "#");
                var phonemeToDelete = (IPhPhoneme)Attach(cache, set, "Phonemes", "PhPhoneme");
                phonemeToDelete.Name.set_String(cache.DefaultAnalWs, "del-phoneme");
                var phonemeForCode = (IPhPhoneme)Attach(cache, set, "Phonemes", "PhPhoneme");
                phonemeForCode.Name.set_String(cache.DefaultAnalWs, "code-phoneme");
                while (phonemeForCode.CodesOS.Count < 2) Attach(cache, phonemeForCode, "Codes", "PhCode");
                var list = ph.PhonRuleFeatsOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                var prod = cache.LangProject.MorphologicalDataOA.ProdRestrictOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                Attach(cache, prod, "Possibilities", "CmPossibility");
                return Guid.Empty;
            }),
            (cache, _) =>
            {
                var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucRepository>().AllInstances().Last(f => f.FeatureSpecsOC.Count > 0);
                var spec = fs.FeatureSpecsOC.First();
                var msaFs = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
                    .Last(m => m.MsFeaturesOA is not null && m.MsFeaturesOA.Guid != fs.Guid);
                var process = cache.ServiceLocator.GetInstance<IMoAffixProcessRepository>().AllInstances().Last();
                var compound = cache.LangProject.MorphologicalDataOA.CompoundRulesOS[^1];
                var stemWithRegion = cache.ServiceLocator.GetInstance<IMoStemNameRepository>().AllInstances()
                    .First(s => s.Name.get_String(cache.DefaultAnalWs)?.Text == "stem-a");
                var stemEmpty = cache.ServiceLocator.GetInstance<IMoStemNameRepository>().AllInstances()
                    .First(s => s.Name.get_String(cache.DefaultAnalWs)?.Text == "stem-b");
                var slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotRepository>().AllInstances().Last();
                var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateRepository>().AllInstances().Last();
                var inflClass = cache.ServiceLocator.GetInstance<IMoInflClassRepository>().AllInstances().Last();
                var ph = cache.LangProject.PhonologicalDataOA;
                var phCtx = ph.ContextsOS[^1];
                var env = ph.EnvironmentsOS[^1];
                var nc = ph.NaturalClassesOS[^1];
                var rules = ph.PhonRulesOS.OfType<IPhRegularRule>().ToArray();
                var ruleToDelete = rules[^3];
                var ruleForRhs = rules[^2];
                var rhs = ruleForRhs.RightHandSidesOS[0];
                var rhsDigest = ((ICompoundOperationHandler)OperationHandlerRegistry.Resolve(
                    PhonologicalRuleDeleteOperationKinds.DeleteRightHandSides, "seed"))
                    .ReadCurrentFootprintEffects(cache, Op(PhonologicalRuleDeleteOperationKinds.DeleteRightHandSides, Id(rhs)))
                    .Single(e => e.Before.ContainsKey("digest")).Before["digest"];
                var ruleCtx = rules[^1].StrucDescOS[0];
                var constraint = ph.FeatConstraintsOS[^1];
                var bdry = ph.PhonemeSetsOS[0].BoundaryMarkersOC.First(m =>
                    m.Guid != LangProjectTags.kguidPhRuleWordBdry && m.Guid != LangProjectTags.kguidPhRuleMorphBdry);
                var phonemes = ph.PhonemeSetsOS[0].PhonemesOC.ToArray();
                var phonemeToDelete = phonemes.First(p => p.Name.get_String(cache.DefaultAnalWs)?.Text == "del-phoneme");
                var code = phonemes.First(p => p.Name.get_String(cache.DefaultAnalWs)?.Text == "code-phoneme").CodesOS[0];
                var prodItem = cache.LangProject.MorphologicalDataOA.ProdRestrictOA.PossibilitiesOS[^1];
                return
                [
                    Op(FsFeatStrucFeatureSpecsOperationKinds.DeleteFeatureSpecs, Id(spec), after: new { }),
                    Op(AffixProcessMemberDeleteOperationKinds.DeleteOutput, Id(process.OutputOS[0]), after: new { }),
                    Op(AffixProcessMemberDeleteOperationKinds.DeleteInput, Id(process.InputOS[0]), after: new { }),
                    Op(CompoundRuleDeleteOperationKinds.Delete, Id(compound), after: new { }),
                    Op(MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures, Id(msaFs), after: new { }),
                    Op(StemNameDeleteOperationKinds.DeleteRegions, Id(stemWithRegion.RegionsOC.First()), after: new { expectedName = "stem-a" }),
                    Op(AffixSlotDeleteOperationKinds.DeleteAffixSlots, Id(slot), after: new { }),
                    Op(AffixTemplateDeleteOperationKinds.DeleteAffixTemplates, Id(template), after: new { }),
                    Op(UnusedObjectDeleteOperationKinds.DeleteInflectionClass, Id(inflClass), after: new { }),
                    Op(StemNameDeleteOperationKinds.DeleteStemNames, Id(stemEmpty), after: new { expectedName = "stem-b" }),
                    Op(AffixProcessMemberDeleteOperationKinds.DeleteContext, Id(phCtx), after: new { }),
                    Op(UnusedObjectDeleteOperationKinds.DeleteEnvironment, Id(env), after: new { }),
                    Op(UnusedObjectDeleteOperationKinds.DeleteNaturalClass, Id(nc), after: new { }),
                    Op(PhonologicalRuleDeleteOperationKinds.DeletePhonRules, Id(ruleToDelete), after: new { }),
                    Op(BoundaryMarkerDeleteOperationKinds.DeleteBoundaryMarkers, Id(bdry), after: new { }),
                    Op(PhonemeDeleteOperationKinds.DeletePhonemes, Id(phonemeToDelete), after: new { }),
                    Op(PhonologicalRuleDeleteOperationKinds.CollectUnusedFeatConstraints, Id(ruleForRhs),
                        after: new { constraints = new[] { Id(constraint).Value } }),
                    Op(PhonologicalRuleDeleteOperationKinds.DeleteRightHandSides, Id(rhs), after: new { graphDigest = rhsDigest }),
                    Op(PhonologicalRuleDeleteOperationKinds.DeleteContexts, Id(ruleCtx), after: new { }),
                    Op(PhonemeDeleteOperationKinds.DeleteCodes, Id(code), after: new { }),
                    Op(UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, Id(prodItem), after: new { }),
                ];
            }));

        add("guide-pattern-edits", new(
            [GuidePatternOperationKinds.Approve, GuidePatternOperationKinds.Reaffirm, GuidePatternOperationKinds.Retire],
            cache =>
            {
                SeededGdrs.Seed(cache);
                return InUnitOfWork(cache, () =>
                {
                    CreateEntry(cache, form: "pa", withMsa: true);
                    var section = GdrSectionSupport.FindAny(cache, "GDR-2")!;
                    var createOp = GuidePatternCreateSample().Operations(cache, section.Guid)[0];
                    OperationHandlerRegistry.Resolve(GuidePatternOperationKinds.Create, "seed").ApplyAndCaptureEffect(cache, createOp, []);
                    return createOp.EntityId!.Value.ToGuid();
                });
            },
            (cache, patternGuid) =>
            {
                var pattern = (ICmPossibility)cache.ServiceLocator.ObjectRepository.GetObject(patternGuid);
                var section = (ICmPossibility)pattern.Owner;
                var msa = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances().First();
                var stamp = GuideClaimStamp.Of(section);
                var morphemes = GuideMorphemeStamp.Of([msa], []);
                var id = CanonicalId.FromGuid(patternGuid);
                return
                [
                    Op(GuidePatternOperationKinds.Approve, id, after: new
                    {
                        by = "person", at = "2026-01-01T00:00:00Z", lineEntity = CanonicalId.Mint().Value,
                    }),
                    Op(GuidePatternOperationKinds.Reaffirm, id, after: new
                    {
                        by = "person", at = "2026-01-02T00:00:00Z", reason = "checked",
                        stamp, morphemes, lineEntity = CanonicalId.Mint().Value,
                    }),
                    Op(GuidePatternOperationKinds.Retire, id, after: new
                    {
                        by = "person", at = "2026-01-03T00:00:00Z",
                        lineEntity = CanonicalId.Mint().Value,
                    }),
                ];
            }));
        add(GdrSectionOperationKinds.Move, new(GdrSectionOperationKinds.Move,
            cache => { SeededGdrs.Seed(cache); return GdrSectionSupport.FindAny(cache, "GDR-2")!.Guid; },
            (cache, gdr2Guid) =>
            {
                var gdr1 = GdrSectionSupport.FindAny(cache, "GDR-1")!;
                return [Op(GdrSectionOperationKinds.Move, CanonicalId.FromGuid(gdr2Guid),
                    after: new { from = "", parent = Id(gdr1).Value })];
            }));

        add(AttributionOperationKinds.AppendToBibliography, new(AttributionOperationKinds.AppendToBibliography,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "pa").Guid),
            (cache, entryGuid) => [Op(AttributionOperationKinds.AppendToBibliography, CanonicalId.FromGuid(entryGuid),
                after: new { ws = AnalWs(cache), text = "Smith 2000", separator = "; " })]));
        add(AttributionOperationKinds.ReplaceInBibliography, new(AttributionOperationKinds.ReplaceInBibliography,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa");
                var ws = cache.WritingSystemFactory.GetWsFromStr(AnalWs(cache));
                entry.Bibliography.set_String(ws, TsStringUtils.MakeString("Smith 2000", ws));
                return entry.Guid;
            }),
            (cache, entryGuid) => [Op(AttributionOperationKinds.ReplaceInBibliography, CanonicalId.FromGuid(entryGuid),
                after: new { ws = AnalWs(cache), oldText = "Smith 2000", newText = "Jones 2020" })]));
        add(AttributionOperationKinds.AppendToDescription, new(AttributionOperationKinds.AppendToDescription, NoSeed,
            (cache, _) => [Op(AttributionOperationKinds.AppendToDescription, Id(cache.LangProject),
                after: new { ws = AnalWs(cache), text = "Corpus note", separator = "; " })]));

        add(AlternateFormRetirementOperationKinds.DeleteAlternateForm, new(AlternateFormRetirementOperationKinds.DeleteAlternateForm,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa");
                var keep = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                var drop = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(keep);
                entry.AlternateFormsOS.Add(drop);
                keep.Form.set_String(cache.DefaultVernWs, "pa2");
                drop.Form.set_String(cache.DefaultVernWs, "pa2");
                keep.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                drop.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                return entry.Guid;
            }),
            (cache, entryGuid) =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryGuid);
                var keep = entry.AlternateFormsOS[0];
                var drop = entry.AlternateFormsOS[1];
                return [Op(AlternateFormRetirementOperationKinds.DeleteAlternateForm, CanonicalId.FromGuid(entryGuid), after: new
                {
                    forms = new[] { Id(drop).Value },
                    duplicateSurvivors = new[] { Id(keep).Value },
                    formWitnesses = new[]
                    {
                        new { form = Id(drop).Value, semanticDigest = AllomorphRetirementSemanticDigest.Compute(cache, (IMoStemAllomorph)drop) },
                        new { form = Id(keep).Value, semanticDigest = AllomorphRetirementSemanticDigest.Compute(cache, (IMoStemAllomorph)keep) },
                    },
                    before = new[] { Id(keep).Value, Id(drop).Value },
                    after = new[] { Id(keep).Value },
                })];
            }));
        add(LexEntryLexemeFormOperationKinds.DeleteLexemeForm, new(LexEntryLexemeFormOperationKinds.DeleteLexemeForm,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "pa").Guid),
            (_, entryGuid) => [Op(LexEntryLexemeFormOperationKinds.DeleteLexemeForm, CanonicalId.FromGuid(entryGuid), after: new { })]));
        add(MorphoSyntaxAnalysisDeleteOperationKinds.Delete, new(MorphoSyntaxAnalysisDeleteOperationKinds.Delete,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "pa", withMsa: true).MorphoSyntaxAnalysesOC.First().Guid),
            (_, msaGuid) => [Op(MorphoSyntaxAnalysisDeleteOperationKinds.Delete, CanonicalId.FromGuid(msaGuid), after: new { })]));
        add(RetireRedundantZeroAffixOperationKinds.DeleteGraph, new(RetireRedundantZeroAffixOperationKinds.DeleteGraph,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "^0", affix: true, withSense: true);
                entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create());
                return entry.Guid;
            }),
            (cache, entryGuid) =>
            {
                var graph = RedundantZeroAffixGraphReader.Read(cache, CanonicalId.FromGuid(entryGuid));
                return [Op(RetireRedundantZeroAffixOperationKinds.DeleteGraph, CanonicalId.FromGuid(entryGuid), after: new
                {
                    graphDigest = graph.Digest,
                    members = graph.Members.Select(m => new { id = m.Id.Value, className = m.ClassName, owner = m.Owner?.Value }).ToArray(),
                    optionalSlots = Array.Empty<string>(),
                })];
            }));
        add(LexEntryRemoveOperationKinds.Remove, new(LexEntryRemoveOperationKinds.Remove,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "pa").Guid),
            (cache, entryGuid) => [Op(LexEntryRemoveOperationKinds.Remove, CanonicalId.FromGuid(entryGuid),
                after: new { lexicon = Id(cache.LangProject.LexDbOA).Value })]));
        add(AlternateFormRemoveOperationKinds.Remove, new(AlternateFormRemoveOperationKinds.Remove,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa");
                var alt = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alt);
                alt.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                return entry.Guid;
            }),
            (cache, entryGuid) =>
            {
                var alt = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryGuid).AlternateFormsOS[0];
                return [Op(AlternateFormRemoveOperationKinds.Remove, CanonicalId.FromGuid(entryGuid),
                    after: new { form = Id(alt).Value })];
            }));
        add(AffixProcessDeleteOperationKinds.Delete, new(AffixProcessDeleteOperationKinds.Delete,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa", affix: true);
                var process = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
                entry.AlternateFormsOS.Add(process);
                process.MorphTypeRA = entry.LexemeFormOA.MorphTypeRA;
                return process.Guid;
            }),
            (cache, processGuid) =>
            {
                var process = cache.ServiceLocator.GetInstance<IMoAffixProcessRepository>().GetObject(processGuid);
                return [Op(AffixProcessDeleteOperationKinds.Delete, CanonicalId.FromGuid(processGuid), after: new
                {
                    entry = Id(process.Owner).Value,
                    lexeme = false,
                    replacement = (string?)null,
                    graphDigest = OwnedGraphGuard.Digest(cache, process),
                    members = OwnedGraphGuard.Members(process).Select(m => Id(m).Value).ToArray(),
                })];
            }));

        add(VariantLinkOperationKinds.Set, new(VariantLinkOperationKinds.Set,
            cache => InUnitOfWork(cache, () =>
            {
                var m1 = CreateEntry(cache, form: "m1");
                var m2 = CreateEntry(cache, form: "m2");
                var v = CreateEntry(cache, form: "v");
                var r = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
                v.EntryRefsOS.Add(r);
                r.RefType = LexEntryRefTags.krtVariant;
                r.ComponentLexemesRS.Add(m1);
                r.VariantEntryTypesRS.Add(cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.OfType<ILexEntryType>().First());
                return r.Guid;
            }),
            (cache, refGuid) =>
            {
                var r = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>().GetObject(refGuid);
                var target = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(e => e.Guid != r.Owner.Guid && e.Guid != r.ComponentLexemesRS[0].Guid);
                var type = cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.OfType<ILexEntryType>().First();
                return [Op(VariantLinkOperationKinds.Set, CanonicalId.FromGuid(refGuid), after: new
                {
                    component = Id(target).Value,
                    variantType = Id(type).Value,
                    expectedComponents = new[] { Id(r.ComponentLexemesRS[0]).Value },
                    expectedTypes = new[] { Id(r.VariantEntryTypesRS[0]).Value },
                })];
            }));
        add(VariantLinkOperationKinds.Delete, new(VariantLinkOperationKinds.Delete,
            cache => InUnitOfWork(cache, () =>
            {
                var m1 = CreateEntry(cache, form: "udm1");
                var v = CreateEntry(cache, form: "udv", withSense: true);
                var r = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
                v.EntryRefsOS.Add(r);
                r.RefType = LexEntryRefTags.krtVariant;
                r.ComponentLexemesRS.Add(m1);
                r.VariantEntryTypesRS.Add(cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.OfType<ILexEntryType>().First());
                return r.Guid;
            }),
            (cache, refGuid) =>
            {
                var r = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>().GetObject(refGuid);
                return [Op(VariantLinkOperationKinds.Delete, CanonicalId.FromGuid(refGuid), after: new
                {
                    expectedComponents = r.ComponentLexemesRS.Select(x => Id(x).Value).ToArray(),
                    expectedTypes = r.VariantEntryTypesRS.Select(x => Id(x).Value).ToArray(),
                })];
            }));
        add(VariantLinkOperationKinds.RemoveComponent, new(VariantLinkOperationKinds.RemoveComponent,
            cache => InUnitOfWork(cache, () =>
            {
                var m1 = CreateEntry(cache, form: "urm1");
                var m2 = CreateEntry(cache, form: "urm2");
                var v = CreateEntry(cache, form: "urv", withSense: true);
                var r = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
                v.EntryRefsOS.Add(r);
                r.RefType = LexEntryRefTags.krtVariant;
                r.ComponentLexemesRS.Add(m1);
                r.ComponentLexemesRS.Add(m2);
                r.VariantEntryTypesRS.Add(cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.OfType<ILexEntryType>().First());
                return r.Guid;
            }),
            (cache, refGuid) =>
            {
                var r = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>().GetObject(refGuid);
                return [Op(VariantLinkOperationKinds.RemoveComponent, CanonicalId.FromGuid(refGuid), after: new
                {
                    component = Id(r.ComponentLexemesRS[0]).Value,
                    expectedComponents = r.ComponentLexemesRS.Select(x => Id(x).Value).ToArray(),
                    expectedTypes = r.VariantEntryTypesRS.Select(x => Id(x).Value).ToArray(),
                })];
            }));
        add(UnusedObjectDeleteOperationKinds.DeleteInflectionFeature, new(UnusedObjectDeleteOperationKinds.DeleteInflectionFeature,
            cache => InUnitOfWork(cache, () =>
            {
                var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "unused-feat");
                var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, "unused-val");
                return feature.Guid;
            }),
            (_, featureGuid) => [Op(UnusedObjectDeleteOperationKinds.DeleteInflectionFeature,
                CanonicalId.FromGuid(featureGuid), after: new { })]));
        add(UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue, new(UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue,
            cache => InUnitOfWork(cache, () =>
            {
                var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "feat-with-two");
                var kept = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(kept);
                kept.Name.set_String(cache.DefaultAnalWs, "kept-val");
                var unused = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(unused);
                unused.Name.set_String(cache.DefaultAnalWs, "unused-val");
                return unused.Guid;
            }),
            (_, valueGuid) => [Op(UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue,
                CanonicalId.FromGuid(valueGuid), after: new { })]));
        add(UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature, new(UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature,
            cache => InUnitOfWork(cache, () =>
            {
                var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "unused-ph-feat");
                var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, "plus");
                return feature.Guid;
            }),
            (_, featureGuid) => [Op(UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature,
                CanonicalId.FromGuid(featureGuid), after: new { })]));
        add(LexExampleOperationKinds.Move, new(LexExampleOperationKinds.Move,
            cache => InUnitOfWork(cache, () =>
            {
                var e = CreateEntry(cache, form: "pa", withSense: true);
                var s2 = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(Guid.NewGuid(), e);
                var ex = cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create();
                e.SensesOS[0].ExamplesOS.Add(ex);
                return ex.Guid;
            }),
            (cache, exGuid) =>
            {
                var ex = cache.ServiceLocator.GetInstance<ILexExampleSentenceRepository>().GetObject(exGuid);
                var from = (ILexSense)ex.Owner;
                var to = ((ILexEntry)from.Owner).SensesOS.First(s => s.Guid != from.Guid);
                return [Op(LexExampleOperationKinds.Move, CanonicalId.FromGuid(exGuid),
                    after: new { fromSense = Id(from).Value, toSense = Id(to).Value })];
            }));

        add(LexSenseDeleteOperationKinds.DeleteSense, new(LexSenseDeleteOperationKinds.DeleteSense,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "pa", withSense: true).SensesOS[0].Guid),
            (_, senseGuid) => [Op(LexSenseDeleteOperationKinds.DeleteSense, CanonicalId.FromGuid(senseGuid),
                after: new { msa = (string?)null, variant = (string?)null })]));
        add(LexSenseRemoveOperationKinds.Remove, new(LexSenseRemoveOperationKinds.Remove,
            cache => InUnitOfWork(cache, () =>
            {
                var entry = CreateEntry(cache, form: "pa", withSense: true, withMsa: true, gloss: "first");
                cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(Guid.NewGuid(), entry);
                return entry.SensesOS[0].Guid;
            }),
            (cache, senseGuid) =>
            {
                var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseGuid);
                return [Op(LexSenseRemoveOperationKinds.Remove, CanonicalId.FromGuid(senseGuid), after: new
                {
                    owner = Id(sense.Owner).Value, topLevel = true, entry = Id(sense.Owner).Value,
                    msas = Array.Empty<string>(),
                })];
            }));
        add(LexSenseMergeOperationKinds.Merge, new(LexSenseMergeOperationKinds.Merge,
            cache => InUnitOfWork(cache, () =>
            {
                var e = CreateEntry(cache, form: "pa", withSense: true, gloss: "one");
                var s2 = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(Guid.NewGuid(), e);
                s2.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("one", cache.DefaultAnalWs));
                return e.SensesOS[0].Guid;
            }),
            (cache, senseGuid) =>
            {
                var s1 = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseGuid);
                var e = (ILexEntry)s1.Owner;
                var s2 = e.SensesOS.First(s => s.Guid != senseGuid);
                return [Op(LexSenseMergeOperationKinds.Merge, CanonicalId.FromGuid(senseGuid), after: new
                {
                    owner = Id(e).Value, topLevel = true, into = Id(s2).Value, force = false,
                })];
            }));
        add(LexSenseMoveOperationKinds.MoveToEntry, new(LexSenseMoveOperationKinds.MoveToEntry,
            cache => InUnitOfWork(cache, () =>
            {
                var e1 = CreateEntry(cache, form: "pa", withSense: true, withMsa: true);
                e1.SensesOS[0].MorphoSyntaxAnalysisRA = e1.MorphoSyntaxAnalysesOC.First();
                cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(Guid.NewGuid(), e1);
                CreateEntry(cache, form: "pb", withMsa: true);
                return e1.SensesOS[0].Guid;
            }),
            (cache, senseGuid) =>
            {
                var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseGuid);
                var fromEntry = (ILexEntry)sense.Owner;
                var toEntry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(e => e.Guid != fromEntry.Guid && e.SensesOS.Count == 0);
                return [Op(LexSenseMoveOperationKinds.MoveToEntry, CanonicalId.FromGuid(senseGuid), after: new
                {
                    entry = Id(toEntry).Value, msa = Id(toEntry.MorphoSyntaxAnalysesOC.First()).Value,
                    fromEntry = Id(fromEntry).Value, deleteMsa = Id(sense.MorphoSyntaxAnalysisRA).Value,
                })];
            }));

        add("scripture-source-edits", new(
            [
                ScriptureSourceOperationKinds.SetName,
                ScriptureSourceOperationKinds.SetContext,
                ScriptureSourceOperationKinds.SetVersification,
                ScriptureSourceOperationKinds.SetStatus,
                ScriptureSourceOperationKinds.SetPath,
            ],
            cache => SeedScriptureSourceAndAnalysis(cache, withOtherApproval: false),
            (cache, sourceGuid) =>
            {
                var id = CanonicalId.FromGuid(sourceGuid);
                return
                [
                    Op(ScriptureSourceOperationKinds.SetName, id, after: new { name = "Updated Bible" }),
                    Op(ScriptureSourceOperationKinds.SetContext, id, after: new { context = "MAT" }),
                    Op(ScriptureSourceOperationKinds.SetVersification, id, after: new { versification = "Original" }),
                    Op(ScriptureSourceOperationKinds.SetStatus, id, after: new { status = "Removed" }),
                    Op(ScriptureSourceOperationKinds.SetPath, id, after: new { path = "corpora-moved" }),
                ];
            }));

        add(HumanJudgmentCustomFieldOperationKinds.Set, new(HumanJudgmentCustomFieldOperationKinds.Set,
            cache =>
            {
                NotebookJudgmentFixture.InitializeReservedField(cache);
                return InUnitOfWork(cache, () => OwningFieldCapabilityTests.MakeOwner(cache, "RnGenericRec").Guid);
            },
            (cache, recGuid) =>
            {
                var recordId = CanonicalId.FromGuid(recGuid);
                var subject = new ObjectJudgmentSubject(new("LexEntry", CanonicalId.Mint().Value, null));
                var judgment = new HumanJudgment(Id(cache.LangProject).Value, CanonicalId.Mint().Value,
                    recordId.Value, [],
                    new DispositionJudgment(subject, "M-family", ParsimonyDispositionKind.Keep,
                        "sha256:" + new string('a', 64), "test-evidence-v1", "LexEntry", "keep"),
                    Actor: new JudgmentActor(JudgmentActorKind.Agent, "agent", "Agent"));
                return [Op(HumanJudgmentCustomFieldOperationKinds.Set, recordId,
                    after: new { text = HumanJudgmentCodec.Format(judgment).Data })];
            }));

        add(TextRichStringOperationKinds.Set, new(TextRichStringOperationKinds.Set,
            cache => InUnitOfWork(cache, () => CreateEntry(cache, form: "pa").Guid),
            (cache, entryGuid) => [Op(TextRichStringOperationKinds.Set, CanonicalId.FromGuid(entryGuid),
                after: new TextRichStringPayload("LexEntry.Comment", AnalWs(cache),
                    [new TextRun("rich note", AnalWs(cache))],
                    new("", RichTextRuns.Digest(null, cache.WritingSystemFactory))).ToJson())]));

        add("partOfSpeech-inflectableFeats", new(
            [
                PartOfSpeechInflectableFeatsOperationKinds.AddRefInflectableFeats,
                PartOfSpeechInflectableFeatsOperationKinds.RemoveRefInflectableFeats,
            ],
            cache => InUnitOfWork(cache, () =>
            {
                EnsureCategories(cache);
                var pos = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().First();
                Attach(cache, cache.LangProject.MsFeatureSystemOA, "Features", "FsClosedFeature");
                var removeFeat = (IFsFeatDefn)Attach(cache, cache.LangProject.MsFeatureSystemOA, "Features", "FsClosedFeature");
                pos.InflectableFeatsRC.Add(removeFeat);
                return pos.Guid;
            }),
            (cache, posGuid) =>
            {
                var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(posGuid);
                var existing = pos.InflectableFeatsRC.First();
                var added = cache.LangProject.MsFeatureSystemOA.FeaturesOC.First(f => f.Guid != existing.Guid);
                return
                [
                    Op(PartOfSpeechInflectableFeatsOperationKinds.AddRefInflectableFeats,
                        CanonicalId.FromGuid(posGuid), after: new { member = Id(added).Value }),
                    Op(PartOfSpeechInflectableFeatsOperationKinds.RemoveRefInflectableFeats,
                        CanonicalId.FromGuid(posGuid), after: new { member = Id(existing).Value }),
                ];
            }));

        add(UnusedObjectDeleteOperationKinds.DeleteTextSegmentNote, new(UnusedObjectDeleteOperationKinds.DeleteTextSegmentNote,
            cache => InUnitOfWork(cache, () =>
            {
                var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create(Guid.NewGuid());
                text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create(Guid.NewGuid());
                var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(Guid.NewGuid());
                text.ContentsOA.ParagraphsOS.Add(para);
                para.Contents = TsStringUtils.MakeString("hi.", cache.DefaultVernWs);
                while (para.SegmentsOS.Count > 0) para.SegmentsOS.RemoveAt(para.SegmentsOS.Count - 1);
                var seg = cache.ServiceLocator.GetInstance<ISegmentFactory>().Create(para, 0, cache, Guid.NewGuid());
                var note = cache.ServiceLocator.GetInstance<INoteFactory>().Create();
                seg.NotesOS.Add(note);
                return note.Guid;
            }),
            (_, noteGuid) => [Op(UnusedObjectDeleteOperationKinds.DeleteTextSegmentNote, CanonicalId.FromGuid(noteGuid), after: new { })]));

        add("writing-system-edits", new(
            [
                LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis,
                LangProjectVernacularWritingSystemOperationKinds.AddVernacular,
                LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular,
                LangProjectWritingSystemOperationKinds.SetCharacterClass,
                LangProjectHomographWsOperationKinds.SetHomographWs,
            ],
            NoSeed,
            (cache, _) =>
            {
                var lp = Id(cache.LangProject);
                return
                [
                    Op(LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis, lp, after: new { ws = "en-x-uniq", name = "Unique glosses" }),
                    Op(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, lp, after: new { ws = "ta-Latn", name = "Tamil" }),
                    Op(LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular, lp, after: new { ws = "ta-Latn" }),
                    Op(LangProjectWritingSystemOperationKinds.SetCharacterClass, lp,
                        after: new { ws = VernWs(cache), @class = "wordForming", characters = new[] { "'" } }),
                    Op(LangProjectHomographWsOperationKinds.SetHomographWs, lp, after: new { ws = "ta-Latn" }),
                ];
            }));

        add("custom-fields-set", new(
            [
                CustomFieldOperationKinds.SetAlternative, CustomFieldOperationKinds.SetString,
                CustomFieldOperationKinds.SetInteger, CustomFieldOperationKinds.SetReference,
                CustomFieldOperationKinds.AddReference,
            ],
            cache => SeedCustomFields(cache, populate: false),
            (cache, entryGuid) =>
            {
                var id = CanonicalId.FromGuid(entryGuid);
                var pos = Id(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0]).Value;
                var anal = AnalWs(cache);
                return
                [
                    Op(CustomFieldOperationKinds.SetAlternative, id, after: new { field = "CfAlt", ws = anal, text = "val" }),
                    Op(CustomFieldOperationKinds.SetString, id, after: new { field = "CfStr", ws = anal, text = "val" }),
                    Op(CustomFieldOperationKinds.SetInteger, id, after: new { field = "CfInt", value = 7 }),
                    Op(CustomFieldOperationKinds.SetReference, id, after: new { field = "CfRef", @ref = pos }),
                    Op(CustomFieldOperationKinds.AddReference, id, after: new { field = "CfCol", member = pos }),
                ];
            }));
        add("custom-fields-clear", new(
            [
                CustomFieldOperationKinds.ClearAlternative, CustomFieldOperationKinds.ClearString,
                CustomFieldOperationKinds.ClearInteger, CustomFieldOperationKinds.ClearReference,
                CustomFieldOperationKinds.RemoveReference,
            ],
            cache => SeedCustomFields(cache, populate: true),
            (cache, entryGuid) =>
            {
                var id = CanonicalId.FromGuid(entryGuid);
                var pos = Id(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0]).Value;
                var anal = AnalWs(cache);
                return
                [
                    Op(CustomFieldOperationKinds.ClearAlternative, id, after: new { field = "CfAlt", ws = anal }),
                    Op(CustomFieldOperationKinds.ClearString, id, after: new { field = "CfStr", ws = anal }),
                    Op(CustomFieldOperationKinds.ClearInteger, id, after: new { field = "CfInt" }),
                    Op(CustomFieldOperationKinds.ClearReference, id, after: new { field = "CfRef" }),
                    Op(CustomFieldOperationKinds.RemoveReference, id, after: new { field = "CfCol", member = pos }),
                ];
            }));
    }

    private static Guid SeedCustomFields(LcmCache cache, bool populate)
    {
        SeedCategories(cache);
        return InUnitOfWork(cache, () =>
        {
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var pos = metadata.GetClassId("PartOfSpeech");
            var cfAlt = AddCustom(metadata, "LexEntry", "CfAlt", CellarPropertyType.MultiUnicode, 0);
            var cfStr = AddCustom(metadata, "LexEntry", "CfStr", CellarPropertyType.String, 0);
            var cfInt = AddCustom(metadata, "LexEntry", "CfInt", CellarPropertyType.Integer, 0);
            var cfRef = AddCustom(metadata, "LexEntry", "CfRef", CellarPropertyType.ReferenceAtomic, pos);
            var cfCol = AddCustom(metadata, "LexEntry", "CfCol", CellarPropertyType.ReferenceCollection, pos);
            var entry = CreateEntry(cache, form: "cf");
            if (populate)
            {
                var posObj = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0];
                var data = cache.DomainDataByFlid;
                data.SetMultiStringAlt(entry.Hvo, cfAlt, cache.DefaultAnalWs, TsStringUtils.MakeString("old", cache.DefaultAnalWs));
                data.SetString(entry.Hvo, cfStr, TsStringUtils.MakeString("old", cache.DefaultAnalWs));
                data.SetInt(entry.Hvo, cfInt, 42);
                data.SetObjProp(entry.Hvo, cfRef, posObj.Hvo);
                data.Replace(entry.Hvo, cfCol, 0, 0, [posObj.Hvo], 1);
            }
            return entry.Guid;
        });

        static int AddCustom(IFwMetaDataCacheManaged metadata, string cls, string name, CellarPropertyType type, int dst) =>
            metadata.AddCustomField(cls, name, type, dst, string.Empty, 0, Guid.Empty);
    }

    private static void AddGeneratedFieldEditSamples(
        Dictionary<string, Sample> samples, Action<string, Sample> add)
    {
        var covered = samples.Values.SelectMany(sample => sample.Kinds).ToHashSet(StringComparer.Ordinal);
        var pending = new List<(string Kind, FieldWriteCapability Write)>();
        foreach (var kind in OperationHandlerRegistry.RegisteredKinds.Order(StringComparer.Ordinal))
        {
            if (covered.Contains(kind)) continue;
            var write = OperationHandlerRegistry.FieldWrites(kind)
                .FirstOrDefault(w => w.Verb is not (RecordWriteVerb.AddObject or RecordWriteVerb.RemoveObject) &&
                    w.DeclaringClass != CustomFieldOperationKinds.DeclaringClass);
            if (write is not null) pending.Add((kind, write));
        }

        foreach (var group in pending.GroupBy(item => (
            Class: item.Write.OwnerClass ?? item.Write.DeclaringClass,
            ClearOrMove: IsClearOrMove(item.Write.Verb))))
        {
            var items = group.ToArray();
            var label = $"field-edits-{group.Key.Class}-{(group.Key.ClearOrMove ? "clear" : "set")}";
            add(label, new(
                items.Select(item => item.Kind).ToArray(),
                cache => InUnitOfWork(cache, () => SeedFieldEditTarget(cache, group.Key.Class, items)),
                (cache, targetGuid) => BuildFieldEditOperations(cache, targetGuid, items)));
        }
    }

    private static bool IsClearOrMove(RecordWriteVerb verb) =>
        verb is RecordWriteVerb.Clear or RecordWriteVerb.ClearAlternative or RecordWriteVerb.ClearRich or
            RecordWriteVerb.RemoveReference or RecordWriteVerb.MoveObject or RecordWriteVerb.MoveReference;

    private static Guid SeedFieldEditTarget(LcmCache cache, string className, (string Kind, FieldWriteCapability Write)[] items)
    {
        var target = MakeTarget(cache, className);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var data = cache.DomainDataByFlid;
        foreach (var (kind, write) in items)
        {
            var flid = metadata.GetFieldId(write.DeclaringClass, write.Field, false);
            var type = (CellarPropertyType)metadata.GetFieldType(flid);
            if (write.Verb is RecordWriteVerb.AddReference or RecordWriteVerb.RemoveReference or RecordWriteVerb.MoveReference)
            {
                var dstName = TargetClassForField(metadata, write, flid);
                var first = EnsureDestinationMember(cache, target, write, dstName, 0);
                var second = EnsureDestinationMember(cache, target, write, dstName, 1);
                if (write.Verb is RecordWriteVerb.RemoveReference or RecordWriteVerb.MoveReference)
                {
                    var count = data.get_VecSize(target.Hvo, flid);
                    if (count == 0) data.Replace(target.Hvo, flid, 0, 0, [first.Hvo, second.Hvo], 2);
                    else if (count == 1) data.Replace(target.Hvo, flid, 1, 1, [second.Hvo], 1);
                }
            }
            else if (write.Verb == RecordWriteVerb.MoveObject)
            {
                var dstName = TargetClassForField(metadata, write, flid);
                while (data.get_VecSize(target.Hvo, flid) < 2) Attach(cache, target, flid, dstName);
            }
            else if (write.Verb == RecordWriteVerb.Set && type == CellarPropertyType.ReferenceAtomic)
            {
                EnsureDestinationMember(cache, target, write, TargetClassForField(metadata, write, flid), 0);
            }
            else if (write.Verb == RecordWriteVerb.Clear)
            {
                if (type == CellarPropertyType.Boolean) data.SetBoolean(target.Hvo, flid, true);
                else if (type == CellarPropertyType.Integer) data.SetInt(target.Hvo, flid, 1);
                else if (type == CellarPropertyType.ReferenceAtomic && data.get_ObjectProp(target.Hvo, flid) == 0)
                {
                    var dst = EnsureDestinationMember(cache, target, write, TargetClassForField(metadata, write, flid), 0);
                    data.SetObjProp(target.Hvo, flid, dst.Hvo);
                }
            }
            else if (write.Verb == RecordWriteVerb.ClearAlternative)
            {
                var ws = write.DeclaringClass is "PhCode" or "LexPronunciation" ? cache.DefaultVernWs : cache.DefaultAnalWs;
                data.SetMultiStringAlt(target.Hvo, flid, ws, TsStringUtils.MakeString("old", ws));
            }
            else if (write.Verb == RecordWriteVerb.ClearRich)
            {
                if (type == CellarPropertyType.MultiString)
                    data.SetMultiStringAlt(target.Hvo, flid, cache.DefaultAnalWs, TsStringUtils.MakeString("old", cache.DefaultAnalWs));
                else
                    data.SetString(target.Hvo, flid, TsStringUtils.MakeString("old", cache.DefaultAnalWs));
            }
            else if (kind == PhEnvironmentStringRepresentationOperationKinds.Set)
            {
                if (cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Count == 0)
                    Attach(cache, cache.LangProject.PhonologicalDataOA, "PhonemeSets", "PhPhonemeSet");
                var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0];
                if (set.PhonemesOC.Count == 0)
                {
                    var phoneme = (IPhPhoneme)Attach(cache, set, "Phonemes", "PhPhoneme");
                    var code = (IPhCode)Attach(cache, phoneme, "Codes", "PhCode");
                    code.Representation.set_String(cache.DefaultVernWs, "a");
                }
            }
            else if (kind == PhMetathesisRuleStrucChangeOperationKinds.Set)
            {
                var rule = (IPhMetathesisRule)target;
                while (rule.StrucDescOS.Count < 2) Attach(cache, rule, "StrucDesc", "PhSimpleContextSeg");
            }
        }
        return target.Guid;
    }

    private static OperationEnvelope[] BuildFieldEditOperations(
        LcmCache cache, Guid targetGuid, (string Kind, FieldWriteCapability Write)[] items)
    {
        var target = cache.ServiceLocator.ObjectRepository.GetObject(targetGuid);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var data = cache.DomainDataByFlid;
        var result = new List<OperationEnvelope>(items.Length);
        foreach (var (kind, write) in items)
        {
            var flid = metadata.GetFieldId(write.DeclaringClass, write.Field, false);
            var type = (CellarPropertyType)metadata.GetFieldType(flid);
            if (kind == PhEnvironmentStringRepresentationOperationKinds.Set)
            {
                var phoneme = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.First();
                var ctx = new EnvironmentContext(Phoneme: Id(phoneme));
                var text = AuthorEnvironmentComposer.RenderPattern(cache, [ctx], []);
                result.Add(Op(kind, Id(target), after: new { ws = VernWs(cache), text, left = new[] { new { phoneme = Id(phoneme).Value } }, right = Array.Empty<object>() }));
                continue;
            }
            if (kind == PhMetathesisRuleStrucChangeOperationKinds.Set)
            {
                result.Add(Op(kind, Id(target), after: new
                {
                    leftEnvironment = -1, leftSwitch = 0, middle = -1, rightSwitch = 1, rightEnvironment = -1,
                }));
                continue;
            }
            if (kind == PhSegmentRuleDirectionOperationKinds.SetDirection ||
                kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)
            {
                result.Add(Op(kind, Id(target), after: new { value = 2 }));
                continue;
            }

            switch (write.Verb)
            {
                case RecordWriteVerb.SetAlternative:
                {
                    var ws = write.DeclaringClass is "PhCode" or "LexPronunciation" ? VernWs(cache) : AnalWs(cache);
                    result.Add(Op(kind, Id(target), after: new { ws, text = "det-alt" }));
                    break;
                }
                case RecordWriteVerb.ClearAlternative:
                {
                    var ws = write.DeclaringClass is "PhCode" or "LexPronunciation" ? VernWs(cache) : AnalWs(cache);
                    result.Add(Op(kind, Id(target), after: new { ws }));
                    break;
                }
                case RecordWriteVerb.SetPlainRich:
                    result.Add(Op(kind, Id(target), after: new { ws = AnalWs(cache), text = "det-rich" }));
                    break;
                case RecordWriteVerb.ClearRich:
                    object clearRichAfter = type == CellarPropertyType.String &&
                        write.DeclaringClass != "RnGenericRec" && write.DeclaringClass != "StTxtPara"
                        ? new { }
                        : new { ws = AnalWs(cache) };
                    result.Add(Op(kind, Id(target), after: clearRichAfter));
                    break;
                case RecordWriteVerb.Set:
                    object setAfter = type switch
                    {
                        CellarPropertyType.Boolean => new { value = true },
                        CellarPropertyType.Integer => new { value = 1 },
                        CellarPropertyType.ReferenceAtomic => new
                        {
                            @ref = Id(FindDestinationMember(cache, target, write, TargetClassForField(metadata, write, flid), 0)).Value,
                        },
                        _ => throw new InvalidOperationException($"Unsupported Set field type {type} on {kind}."),
                    };
                    result.Add(Op(kind, Id(target), after: setAfter));
                    break;
                case RecordWriteVerb.Clear:
                    result.Add(Op(kind, Id(target), after: new { }));
                    break;
                case RecordWriteVerb.AddReference:
                {
                    var member = FindDestinationMember(cache, target, write, TargetClassForField(metadata, write, flid), 0);
                    result.Add(Op(kind, Id(target), after: new { member = Id(member).Value }));
                    break;
                }
                case RecordWriteVerb.RemoveReference:
                {
                    var member = cache.ServiceLocator.ObjectRepository.GetObject(data.get_VecItem(target.Hvo, flid, 0));
                    result.Add(Op(kind, Id(target), after: new { member = Id(member).Value }));
                    break;
                }
                case RecordWriteVerb.MoveObject:
                case RecordWriteVerb.MoveReference:
                {
                    var first = cache.ServiceLocator.ObjectRepository.GetObject(data.get_VecItem(target.Hvo, flid, 0));
                    var second = cache.ServiceLocator.ObjectRepository.GetObject(data.get_VecItem(target.Hvo, flid, 1));
                    result.Add(Op(kind, Id(target), after: new { member = Id(second).Value },
                        placement: new Placement(after: null, before: Id(first))));
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unsupported verb {write.Verb} on {kind}.");
            }
        }
        return result.ToArray();
    }

    private static string ConcreteTargetClass(IFwMetaDataCacheManaged metadata, int dstClsId)
    {
        var name = metadata.GetClassName(dstClsId);
        return name switch
        {
            "CmObject" or "CmPossibility" => "CmPossibility",
            "FsFeatDefn" => "FsClosedFeature",
            "FsFeatureSpecification" => "FsClosedValue",
            "MoForm" or "MoAffixForm" => "MoAffixAllomorph",
            "MoMorphSynAnalysis" => "MoStemMsa",
            "MoCompoundRule" => "MoEndoCompound",
            "PhNaturalClass" => "PhNCFeatures",
            "PhPhonContext" => "PhSimpleContextSeg",
            "PhSegmentRule" => "PhRegularRule",
            "PhTerminalUnit" => "PhPhoneme",
            _ when !metadata.GetAbstract(dstClsId) => name,
            _ => metadata.GetClassName(metadata.GetAllSubclasses(dstClsId).First(id => !metadata.GetAbstract(id))),
        };
    }

    private static string TargetClassForField(
        IFwMetaDataCacheManaged metadata, FieldWriteCapability write, int flid)
    {
        if (write.DeclaringClass == "LexEntryRef" &&
            write.Field is "ComponentLexemes" or "PrimaryLexemes" or "ShowComplexFormsIn")
            return "LexEntry";
        return ConcreteTargetClass(metadata, metadata.GetDstClsId(flid));
    }

    private static ICmPossibilityList NewPossibilityList(LcmCache cache, string itemClass = "CmPossibility")
    {
        var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
        list.ItemClsid = cache.MetaDataCacheAccessor.GetClassId(itemClass);
        return list;
    }

    private static ICmPossibilityList? ListOwnerForField(LcmCache cache, FieldWriteCapability write) =>
        (write.DeclaringClass, write.Field) switch
        {
            ("LexEntry", "DialectLabels") or ("LexSense", "DialectLabels") =>
                cache.LangProject.LexDbOA.DialectLabelsOA ??= NewPossibilityList(cache),
            ("LexEntry", "DoNotPublishIn") or ("LexEntry", "DoNotShowMainEntryIn")
                or ("LexExampleSentence", "DoNotPublishIn") or ("LexPronunciation", "DoNotPublishIn")
                or ("LexSense", "DoNotPublishIn") =>
                cache.LangProject.LexDbOA.PublicationTypesOA ??= NewPossibilityList(cache),
            ("LexEtymology", "Language") =>
                cache.LangProject.LexDbOA.LanguagesOA ??= NewPossibilityList(cache),
            ("LexPronunciation", "Location") =>
                cache.LangProject.LocationsOA ??= NewPossibilityList(cache, "CmLocation"),
            ("LexSense", "AnthroCodes") =>
                cache.LangProject.AnthroListOA ??= NewPossibilityList(cache, "CmAnthroItem"),
            ("LexSense", "DomainTypes") =>
                cache.LangProject.LexDbOA.DomainTypesOA ??= NewPossibilityList(cache),
            ("LexSense", "SemanticDomains") =>
                cache.LangProject.SemanticDomainListOA ??= NewPossibilityList(cache, "CmSemanticDomain"),
            ("LexSense", "SenseType") =>
                cache.LangProject.LexDbOA.SenseTypesOA ??= NewPossibilityList(cache),
            ("LexSense", "Status") =>
                cache.LangProject.StatusOA ??= NewPossibilityList(cache),
            ("LexSense", "UsageTypes") =>
                cache.LangProject.LexDbOA.UsageTypesOA ??= NewPossibilityList(cache),
            _ => null,
        };

    private static ICmObject EnsureDestinationMember(
        LcmCache cache, ICmObject target, FieldWriteCapability write, string className, int index)
    {
        if (ListOwnerForField(cache, write) is { } list)
        {
            while (list.PossibilitiesOS.Count <= index)
                Attach(cache, list, "Possibilities", className);
            return list.PossibilitiesOS[index];
        }
        var excluded = ExcludedOwnerFor(target, write);
        var existing = FindExistingOfClass(cache, className, excluded);
        while (existing.Count <= index)
        {
            var before = existing.Count;
            MakeTarget(cache, className);
            existing = FindExistingOfClass(cache, className, excluded);
            if (existing.Count <= before)
                throw new InvalidOperationException($"MakeTarget('{className}') did not create a new instance.");
        }
        return existing[index];
    }

    private static ICmObject FindDestinationMember(
        LcmCache cache, ICmObject target, FieldWriteCapability write, string className, int index) =>
        ListOwnerForField(cache, write) is { } list
            ? list.PossibilitiesOS[index]
            : FindExistingOfClass(cache, className, ExcludedOwnerFor(target, write))[index];

    private static Guid? ExcludedOwnerFor(ICmObject target, FieldWriteCapability write) =>
        write.DeclaringClass == "LexEntryRef" ? target.Owner?.Guid : null;

    private static IReadOnlyList<ICmObject> FindExistingOfClass(
        LcmCache cache, string className, Guid? excludedGuid = null)
    {
        var clsid = cache.MetaDataCacheAccessor.GetClassId(className);
        return cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances()
            .Where(item => item.ClassID == clsid && item.Guid != excludedGuid)
            .OrderBy(item => item.Guid)
            .ToArray();
    }

    private static ICmObject MakeTarget(LcmCache cache, string name) => name switch
    {
        "LexDb" => cache.LangProject.LexDbOA,
        "MoMorphData" => cache.LangProject.MorphologicalDataOA,
        "FsClosedValue" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "FsFeatStruc"), "FeatureSpecs", name),
        "FsFeatDefn" => OwningFieldCapabilityTests.MakeOwner(cache, "FsClosedFeature"),
        "FsFeatureSpecification" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "FsFeatStruc"), "FeatureSpecs", "FsClosedValue"),
        "FsFeatStrucType" => Attach(cache, cache.LangProject.MsFeatureSystemOA, "Types", name),
        "FsSymFeatVal" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "FsClosedFeature"), "Values", name),
        "LexEntryInflType" => Attach(cache, cache.LangProject.LexDbOA.VariantEntryTypesOA, "Possibilities", name),
        "LexEntryRef" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "LexEntry"), "EntryRefs", name),
        "LexEtymology" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "LexEntry"), "Etymology", name),
        "LexExampleSentence" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "LexSense"), "Examples", name),
        "LexPronunciation" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "LexEntry"), "Pronunciations", name),
        "MoAdhocProhib" or "MoAlloAdhocProhib" =>
            Attach(cache, cache.LangProject.MorphologicalDataOA, "AdhocCoProhibitions", "MoAlloAdhocProhib"),
        "MoMorphAdhocProhib" =>
            Attach(cache, cache.LangProject.MorphologicalDataOA, "AdhocCoProhibitions", name),
        "MoCompoundRule" or "MoEndoCompound" =>
            Attach(cache, cache.LangProject.MorphologicalDataOA, "CompoundRules", "MoEndoCompound"),
        "MoCopyFromInput" or "MoInsertNC" or "MoInsertPhones" or "MoModifyFromInput" =>
            Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "MoAffixProcess"), "Output", name),
        "MoForm" or "MoAffixForm" => OwningFieldCapabilityTests.MakeOwner(cache, "MoAffixAllomorph"),
        "MoInflAffixSlot" => Attach(cache, MakeTarget(cache, "PartOfSpeech"), "AffixSlots", name),
        "MoInflAffixTemplate" => Attach(cache, MakeTarget(cache, "PartOfSpeech"), "AffixTemplates", name),
        "MoStemAllomorph" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "LexEntry"), "LexemeForm", name),
        "MoStratum" => Attach(cache, cache.LangProject.MorphologicalDataOA, "Strata", name),
        "MoUnclassifiedAffixMsa" =>
            Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "LexEntry"), "MorphoSyntaxAnalyses", name),
        "PartOfSpeech" => OwningFieldCapabilityTests.MakeOwner(cache, name),
        "PhCode" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "PhPhoneme"), "Codes", name),
        "PhEnvironment" => Attach(cache, cache.LangProject.PhonologicalDataOA, "Environments", name),
        "PhFeatureConstraint" => Attach(cache, cache.LangProject.PhonologicalDataOA, "FeatConstraints", name),
        "PhIterationContext" or "PhSequenceContext" or "PhSimpleContextBdry" or "PhSimpleContextNC" or "PhSimpleContextSeg" =>
            Attach(cache, cache.LangProject.PhonologicalDataOA, "Contexts", name),
        "PhNaturalClass" or "PhNCSegments" => Attach(cache, cache.LangProject.PhonologicalDataOA, "NaturalClasses", "PhNCSegments"),
        "PhPhonemeSet" => Attach(cache, cache.LangProject.PhonologicalDataOA, "PhonemeSets", name),
        "PhPhonRuleFeat" => Attach(cache, cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA ??=
            cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create(), "Possibilities", name),
        "PhTerminalUnit" => OwningFieldCapabilityTests.MakeOwner(cache, "PhPhoneme"),
        "ReversalIndexEntry" => Attach(cache, cache.LangProject.LexDbOA.ReversalIndexesOC.FirstOrDefault() ??
            Attach(cache, cache.LangProject.LexDbOA, "ReversalIndexes", "ReversalIndex"), "Entries", name),
        "StTxtPara" => Attach(cache, OwningFieldCapabilityTests.MakeOwner(cache, "StText"), "Paragraphs", name),
        _ => OwningFieldCapabilityTests.MakeOwner(cache, name),
    };

    private static ICmObject Attach(LcmCache cache, ICmObject owner, string field, string childClass) =>
        Attach(cache, owner, cache.MetaDataCacheAccessor.GetFieldId(owner.ClassName, field, true), childClass);

    private static ICmObject Attach(LcmCache cache, ICmObject owner, int flid, string childClass)
    {
        var metadata = cache.MetaDataCacheAccessor;
        var data = cache.DomainDataByFlid;
        var index = (CellarPropertyType)metadata.GetFieldType(flid) switch
        {
            CellarPropertyType.OwningAtomic => -2,
            CellarPropertyType.OwningCollection => -1,
            CellarPropertyType.OwningSequence => data.get_VecSize(owner.Hvo, flid),
            _ => throw new InvalidOperationException($"{owner.ClassName} field {flid} is not owning."),
        };
        var hvo = data.MakeNewObject(metadata.GetClassId(childClass), owner.Hvo, flid, index);
        return cache.ServiceLocator.ObjectRepository.GetObject(hvo);
    }

    private static readonly IReadOnlyDictionary<string, Sample> Samples = BuildSamples();

    [Fact]
    public void DerivedGuidsAreStableForAParentAndRole() =>
        Assert.Equal(Guid.Parse("d8b8218b-22ff-8f6a-9fa4-86d4a260dd97"),
            CreateIdentity.Derived(Guid.Parse("11111111-2222-3333-4444-555555555555"), "left"));

    [Fact]
    public void EveryRegisteredOperationKindHasADeterminismSample()
    {
        OperationRegistryBootstrap.Initialize();
        var registered = OperationHandlerRegistry.RegisteredKinds.ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(registered);

        var sampled = Samples.Values.SelectMany(sample => sample.Kinds).ToHashSet(StringComparer.Ordinal);
        var missing = registered.Where(kind => !sampled.Contains(kind)).Order(StringComparer.Ordinal).ToArray();
        var unknownSampled = sampled.Where(kind => !registered.Contains(kind)).Order(StringComparer.Ordinal).ToArray();

        Assert.True(missing.Length == 0, "Registered kinds missing a determinism sample:\n" + string.Join('\n', missing));
        Assert.True(unknownSampled.Length == 0, "Samples naming unregistered kinds:\n" + string.Join('\n', unknownSampled));
    }

    public static TheoryData<string> SampleNames => new(Samples.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void ApplyingAnOperationToTwoCopiesOfOneProjectMakesTheSameGrammar(string name)
    {
        var sample = Samples[name];
        var seedKey = ResolveSeedKey(sample);
        var resetWs = name == "writing-system-edits";
        string left;
        string right;
        Guid[] vanished;
        string[] unlisted;
        if (seedKey is not null)
        {
            var (snapshotDir, anchor) = shared.GetOrSeedSnapshot(pristine, seedKey, sample.Seed);
            OperationEnvelope[] operations;
            var workPath = shared.RestoreSnapshot(snapshotDir, resetWritingSystems: resetWs);
            using (var trial = new FwDataProjectLoader().LoadScratchCopy(workPath))
            {
                operations = sample.Operations(trial, anchor);
                ApplyOperations(trial, operations);
                left = BaselineSemanticDigest.Compute(trial);
            }
            workPath = shared.RestoreSnapshot(snapshotDir, resetWritingSystems: resetWs);
            using (var apply = new FwDataProjectLoader().LoadScratchCopy(workPath))
            {
                vanished = VanishedBy(apply, operations);
                right = BaselineSemanticDigest.Compute(apply);
            }
            workPath = shared.RestoreSnapshot(snapshotDir, resetWritingSystems: resetWs);
            unlisted = NotListedByDryRun(workPath, operations, vanished);
        }
        else
        {
            var workPath = shared.RestorePristine(pristine);
            OperationEnvelope[] operations;
            using (var trial = new FwDataProjectLoader().LoadPrivateCache(workPath))
            {
                var anchor = sample.Seed(trial);
                new FwDataProjectLoader().SavePrivate(trial);
                operations = sample.Operations(trial, anchor);
                ApplyOperations(trial, operations);
                left = BaselineSemanticDigest.Compute(trial);
            }
            using (var apply = new FwDataProjectLoader().LoadScratchCopy(workPath))
            {
                vanished = VanishedBy(apply, operations);
                right = BaselineSemanticDigest.Compute(apply);
            }
            unlisted = NotListedByDryRun(workPath, operations, vanished);
        }

        Assert.Equal(left, right);
        Assert.Empty(unlisted);
    }

    private static Guid[] VanishedBy(LcmCache cache, OperationEnvelope[] operations)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var before = repository.AllInstances().Select(item => item.Guid).ToArray();
        ApplyOperations(cache, operations);
        return before.Except(repository.AllInstances().Select(item => item.Guid)).ToArray();
    }

    // Apply's rule: each removed object, or an owner of it, is deleted by name or listed.
    private static string[] NotListedByDryRun(string workPath, OperationEnvelope[] operations, Guid[] vanished)
    {
        if (vanished.Length == 0) return [];
        var cache = new FwDataProjectLoader().LoadScratchCopy(workPath);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var removed = vanished.Select(repository.GetObject).Select(item =>
        {
            var chain = new List<Guid>();
            for (ICmObject? each = item; each is not null; each = each.Owner) chain.Add(each.Guid);
            return (item.ClassName, Chain: chain);
        }).ToArray();
        var proposal = new Proposal(
            new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
            CanonicalId.Mint("proposal/"), null, operations);
        var allowed = RemovedObjects.NamedBy(cache, proposal);
        using var scratch = DryRunScratch.Adopt(cache, "operation parity");
        allowed.UnionWith(RemovedObjects.ListedIn(ProposalDryRunner.Run(scratch, proposal).ExpectedEffects));
        return removed.Where(item => !item.Chain.Any(allowed.Contains)).Select(item => item.ClassName)
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static string? ResolveSeedKey(Sample sample)
    {
        if (sample.SeedKey is not null) return sample.SeedKey;
        if (sample.Seed == (Func<LcmCache, Guid>)NoSeed) return NoSeedKey;
        if (sample.Seed == (Func<LcmCache, Guid>)SeedCategories) return CategoriesSeedKey;
        return null;
    }

    private static void ApplyOperations(LcmCache cache, OperationEnvelope[] operations) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "test").ApplyAndCaptureEffect(cache, operation, []);
        });

    public sealed class SharedParityFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-operation-parity-shared-");
        private readonly string _pristineDir;
        private readonly string _workDir;
        private readonly Dictionary<string, (string SnapshotDir, Guid Anchor)> _snapshots = new(StringComparer.Ordinal);
        private string? _fwDataName;
        private bool _workDirInitialized;
        private bool _dirtyWritingSystems;

        public SharedParityFixture()
        {
            Directory.CreateDirectory(_root);
            _pristineDir = Path.Combine(_root, "pristine");
            _workDir = Path.Combine(_root, "work");
        }

        internal (string SnapshotDir, Guid Anchor) GetOrSeedSnapshot(
            PristineProjectFixture pristine, string seedKey, Func<LcmCache, Guid> seed)
        {
            EnsurePristine(pristine);
            if (seedKey == NoSeedKey) return (_pristineDir, Guid.Empty);
            if (_snapshots.TryGetValue(seedKey, out var cached)) return cached;

            var workPath = RestoreSnapshot(_pristineDir, resetWritingSystems: true);
            Guid anchor;
            using (var seeded = new FwDataProjectLoader().LoadPrivateCache(workPath))
            {
                anchor = seed(seeded);
                new FwDataProjectLoader().SavePrivate(seeded);
            }
            var snapshotDir = Path.Combine(_root, "snap-" + _snapshots.Count);
            SnapshotDirectoryAtomic(_workDir, snapshotDir);
            var entry = (snapshotDir, anchor);
            _snapshots[seedKey] = entry;
            return entry;
        }

        internal string RestorePristine(PristineProjectFixture pristine)
        {
            EnsurePristine(pristine);
            var path = RestoreSnapshot(_pristineDir, resetWritingSystems: true);
            _dirtyWritingSystems = true;
            return path;
        }

        internal string RestoreSnapshot(string snapshotDir, bool resetWritingSystems)
        {
            var fwDataPath = Path.Combine(_workDir, _fwDataName!);
            if (!_workDirInitialized || resetWritingSystems || _dirtyWritingSystems)
            {
                QuiesceStoresUnder(_workDir);
                if (Directory.Exists(_workDir))
                    Directory.Delete(_workDir, recursive: true);
                CopyDirectory(snapshotDir, _workDir);
                _workDirInitialized = true;
                _dirtyWritingSystems = resetWritingSystems;
            }
            else
            {
                File.Copy(Path.Combine(snapshotDir, _fwDataName!), fwDataPath, overwrite: true);
            }
            return fwDataPath;
        }

        private void EnsurePristine(PristineProjectFixture pristine)
        {
            if (_fwDataName is not null) return;
            var copiedFwData = pristine.CopyProjectFile();
            _fwDataName = Path.GetFileName(copiedFwData);
            var sourceDir = Path.GetDirectoryName(copiedFwData)!;
            SnapshotDirectoryAtomic(sourceDir, _pristineDir);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
            {
                QuiesceStoresUnder(stagingDir);
                Directory.Delete(stagingDir, recursive: true);
            }
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                {
                    QuiesceStoresUnder(targetDir);
                    Directory.Delete(targetDir, recursive: true);
                }
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                if (Directory.Exists(stagingDir))
                    try { Directory.Delete(stagingDir, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, directory);
                Directory.CreateDirectory(Path.Combine(targetDir, relative));
            }
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Path.GetRelativePath(sourceDir, file);
                var destination = Path.Combine(targetDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void QuiesceStoresUnder(string directory)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var store in Directory.GetFiles(directory, "*.motif.db", SearchOption.AllDirectories))
            {
                try { StoreFiles.Quiesce(store); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        public void Dispose()
        {
            QuiesceStoresUnder(_root);
            if (!Directory.Exists(_root)) return;
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
