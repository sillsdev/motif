using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The component, complex-form-type and abstract columns of the entries subject.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComplexFormQueryTests(PristineProjectFixture pristine)
{
    private const string Columns = "id,component,complex-form-type,abstract";

    private sealed record Seeded(string File, string Stem, string StemSense, string StemSubsense, string Affix, string Derived, string Twice, string Plain, string Variant);

    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;

    private Seeded Seed()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        var services = cache.ServiceLocator;
        Seeded result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var morphTypes = services.GetInstance<IMoMorphTypeRepository>();
            var list = cache.LangProject.LexDbOA.ComplexEntryTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            ILexEntryType Type(string name)
            {
                var type = services.GetInstance<ILexEntryTypeFactory>().Create();
                list.PossibilitiesOS.Add(type);
                type.Name.set_String(cache.DefaultAnalWs, name);
                return type;
            }

            ILexEntry Entry(string form, IMoForm lexeme, Guid morphType)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = morphTypes.GetObject(morphType);
                lexeme.Form.set_String(cache.DefaultVernWs, form);
                return entry;
            }

            ILexEntry Stem(string form) => Entry(form, services.GetInstance<IMoStemAllomorphFactory>().Create(), MoMorphTypeTags.kguidMorphStem);

            void Link(ILexEntry entry, int refType, ILexEntryType? type, params ICmObject[] components)
            {
                var reference = services.GetInstance<ILexEntryRefFactory>().Create();
                entry.EntryRefsOS.Add(reference);
                reference.RefType = refType;
                if (type is not null && refType == LexEntryRefTags.krtComplexForm) reference.ComplexEntryTypesRS.Add(type);
                foreach (var component in components) reference.ComponentLexemesRS.Add(component);
            }

            var derivative = Type("Seeded Derivative");
            var compound = Type("Seeded Compound");
            var stem = Stem("blick");
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            stem.SensesOS.Add(sense);
            var subsense = services.GetInstance<ILexSenseFactory>().Create();
            sense.SensesOS.Add(subsense);
            var affix = Entry("um", services.GetInstance<IMoAffixAllomorphFactory>().Create(), MoMorphTypeTags.kguidMorphSuffix);
            var slot = services.GetInstance<IMoInflAffMsaFactory>().Create();
            affix.MorphoSyntaxAnalysesOC.Add(slot);
            var derived = Stem("blickum");
            Link(derived, LexEntryRefTags.krtComplexForm, derivative, stem, affix);
            var twice = Stem("blickblick");
            twice.LexemeFormOA.IsAbstract = true;
            Link(twice, LexEntryRefTags.krtComplexForm, compound, sense, subsense);
            Link(twice, LexEntryRefTags.krtComplexForm, derivative, affix);
            var plain = Stem("dax");
            // Both kinds of reference on one entry: only the complex-form one names components.
            Link(derived, LexEntryRefTags.krtVariant, null, plain);
            var variant = Stem("blik");
            Link(variant, LexEntryRefTags.krtVariant, null, stem);
            result = new Seeded(file, Id(stem), Id(sense), Id(subsense), Id(affix), Id(derived), Id(twice), Id(plain), Id(variant));
        });
        loader.Save(cache);
        return result;
    }

    private static JsonObject Read(Seeded seeded, string? where, string? select = Columns)
    {
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(null, "entries", "file:" + seeded.File, where, select, Limit: 200), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static JsonObject Row(JsonObject answer, string id) =>
        answer["rows"]!.AsArray().Select(row => row!.AsObject()).Single(row => row["id"]!.GetValue<string>() == id);

    private static string[] List(JsonObject row, string column) =>
        [.. row[column]!.AsArray().Select(item => item!.GetValue<string>())];

    private static string[] Found(Seeded seeded, string where) =>
        [.. Read(seeded, where, "id")["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal)];

    private static string[] Sorted(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

    [Fact]
    public void ComplexFormShowsItsComponentsTypesAndAbstractMark()
    {
        var seeded = Seed();

        var answer = Read(seeded, null);

        var derived = Row(answer, seeded.Derived);
        Assert.Equal([seeded.Stem, seeded.Affix], List(derived, "component"));
        Assert.Equal(["Seeded Derivative"], List(derived, "complexFormType"));
        Assert.False(derived["abstract"]!.GetValue<bool>());
        var twice = Row(answer, seeded.Twice);
        Assert.Equal([seeded.StemSense, seeded.StemSubsense, seeded.Affix], List(twice, "component"));
        Assert.Equal(["Seeded Compound", "Seeded Derivative"], List(twice, "complexFormType"));
        Assert.True(twice["abstract"]!.GetValue<bool>());
        foreach (var id in new[] { seeded.Plain, seeded.Variant })
        {
            Assert.Empty(List(Row(answer, id), "component"));
            Assert.Empty(List(Row(answer, id), "complexFormType"));
        }
    }

    [Fact]
    public void WhereFindsEntriesByTheirComponents()
    {
        var seeded = Seed();

        // A sense component is also found by its entry.
        Assert.Equal(Sorted(seeded.Derived, seeded.Twice), Found(seeded, $"component has {seeded.Stem}"));
        Assert.Equal([seeded.Twice], Found(seeded, $"component has {seeded.StemSense}"));
        Assert.Equal([seeded.Twice], Found(seeded, $"component has {seeded.StemSubsense}"));
        // The derived entry is a variant of the plain one, which is not a component.
        Assert.Empty(Found(seeded, $"component has {seeded.Plain}"));
        Assert.Equal(Sorted(seeded.Derived, seeded.Twice), Found(seeded, $"component has {seeded.Stem} and component has {seeded.Affix}"));
        Assert.Equal([seeded.Twice], Found(seeded, $"component has {seeded.StemSense} and component has {seeded.Affix}"));
        Assert.Equal(Sorted(seeded.Derived, seeded.Twice), Found(seeded, $"component has {CanonicalId.Parse(seeded.Stem).ToGuid()}"));
        Assert.Equal([seeded.Derived], Found(seeded, $"component has {seeded.Stem} and abstract is false"));
        Assert.Equal(0, Read(seeded, $"component has {CanonicalId.FromGuid(Guid.NewGuid()).Value}", "id")["total"]!.GetValue<int>());
    }

    [Fact]
    public void DefaultRowsDoNotCarryTheColumns()
    {
        var seeded = Seed();

        var row = Row(Read(seeded, null, null), seeded.Derived);

        Assert.False(row.ContainsKey("component"));
        Assert.False(row.ContainsKey("complexFormType"));
        Assert.False(row.ContainsKey("abstract"));
        Assert.True(Row(Read(seeded, null, "+component"), seeded.Derived).ContainsKey("component"));
    }
}
