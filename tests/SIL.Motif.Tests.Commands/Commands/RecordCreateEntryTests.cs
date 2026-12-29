using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A record file for a new entry is staged, applied by a person, and the reopened project exports the same record.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RecordCreateEntryTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private const string DraftName = "create-entry";
    private readonly string _folder = MachineScope.UniqueScratch("motif-create-entry-");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }

    private sealed record Seed(string Project, Guid Main, Guid Variant, Guid VariantType, Guid Complex);

    private Seed Seeded()
    {
        Directory.CreateDirectory(_folder);
        using var cache = pristine.NewScratch();
        Guid main = default, variant = default, type = default, complex = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            main = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "zzword");
            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(cache.DefaultAnalWs, "zznoun");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzgloss");
            var lexDb = cache.LangProject.LexDbOA;
            lexDb.VariantEntryTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var kind = services.GetInstance<ILexEntryTypeFactory>().Create();
            lexDb.VariantEntryTypesOA.PossibilitiesOS.Add(kind);
            kind.Name.set_String(cache.DefaultAnalWs, "zzvariant");
            kind.Abbreviation.set_String(cache.DefaultAnalWs, "zzv");
            type = kind.Guid;
            variant = entry.CreateVariantEntryAndBackRef(kind, TsStringUtils.MakeString("zzvar", cache.DefaultVernWs))
                .OwnerOfClass<ILexEntry>().Guid;
            lexDb.ComplexEntryTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var compound = services.GetInstance<ILexEntryTypeFactory>().Create();
            lexDb.ComplexEntryTypesOA.PossibilitiesOS.Add(compound);
            compound.Name.set_String(cache.DefaultAnalWs, "zzcompound");
            compound.Abbreviation.set_String(cache.DefaultAnalWs, "zzc");
            var other = services.GetInstance<ILexEntryFactory>().Create();
            complex = other.Guid;
            var otherForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            other.LexemeFormOA = otherForm;
            otherForm.MorphTypeRA = form.MorphTypeRA;
            otherForm.Form.set_String(cache.DefaultVernWs, "zzcomp");
            var otherMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            other.MorphoSyntaxAnalysesOC.Add(otherMsa);
            otherMsa.PartOfSpeechRA = pos;
            var otherSense = services.GetInstance<ILexSenseFactory>().Create();
            other.SensesOS.Add(otherSense);
            otherSense.MorphoSyntaxAnalysisRA = otherMsa;
            otherSense.Gloss.set_String(cache.DefaultAnalWs, "zzcompgloss");
            var link = services.GetInstance<ILexEntryRefFactory>().Create();
            other.EntryRefsOS.Add(link);
            link.RefType = LexEntryRefTags.krtComplexForm;
            link.ComplexEntryTypesRS.Add(compound);
            link.ComponentLexemesRS.Add(entry);
            link.PrimaryLexemesRS.Add(entry);
        });
        new FwDataProjectLoader().Save(cache);
        return new(cache.ProjectId.Path, main, variant, type, complex);
    }

    private static (ProjectRecordSchemaResult Schema, RecordDocument Document) Exported(LcmCache cache, Guid entry)
    {
        var schema = ProjectRecordSchema.Generate(cache, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(cache, schema);
        var read = RecordFileReader.Read(exporter.Export(entry).Text!, schema.Schema, exporter.CreateReadOptions());
        Assert.False(read.HasErrors);
        return (schema, read.Document!);
    }

    /// <summary>The export of the template as a file for a new record.</summary>
    private string NewFile(Seed seed, Guid template, Action<RecordDocument>? edit = null, string name = "new.md")
    {
        using var cache = new FwDataProjectLoader().LoadCache(seed.Project);
        var (schema, document) = Exported(cache, template);
        document.Base = null;
        document.Data["head-word"] = null;
        document.Data["homograph-number"] = null;
        edit?.Invoke(document);
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, RecordCreatePlanCommandTests.WriteRenamed(document, schema));
        return file;
    }

    /// <summary>The analyses are an unordered collection, which an export lists by GUID.</summary>
    internal static void SortAnalyses(RecordDocument document)
    {
        if (document.Data["morpho-syntax-analyses"] is not RecordList analyses) return;
        var sorted = new RecordList();
        foreach (var analysis in analyses.Items.OfType<RecordObject>().OrderBy(item => item.Guid)) sorted.Add(analysis);
        document.Data["morpho-syntax-analyses"] = sorted;
    }

    private static string Normalized(string text, ProjectRecordSchemaResult schema, ProjectRecordExporter exporter)
    {
        var read = RecordFileReader.Read(text, schema.Schema, exporter.CreateReadOptions());
        Assert.False(read.HasErrors);
        read.Document!.Base = null;
        read.Document.Data["head-word"] = null;
        read.Document.Data["homograph-number"] = null;
        SortAnalyses(read.Document);
        return RecordFileWriter.Write(read.Document, schema.Schema);
    }

    private static string StageFinalizeApply(string project, string file)
    {
        var staged = RecordImportCommand.Run(new(project, file, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        DraftRationale.Author(project, DraftName, "Create an entry", "The record file describes a new entry.");
        var finalized = DraftRationale.Finalize(new(project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        return finalized.Value.ProposalId;
    }

    private void RoundTrips(Func<Seed, Guid> template)
    {
        var seed = Seeded();
        var file = NewFile(seed, template(seed));
        var created = RecordFileReader.Read(File.ReadAllText(file), Exported(new FwDataProjectLoader().LoadCache(seed.Project), seed.Main).Schema.Schema,
            default).Document!.Data.Guid!.Value;
        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
    }

    [Fact]
    public void AMainEntryIsStagedAppliedAndReadsBackAsTheFile() => RoundTrips(seed => seed.Main);

    [Fact]
    public void AnAffixVariantWithInflectionClassesIsRefusedByName()
    {
        var seed = Seeded();
        Guid affixVariant = default;
        using (var cacheLease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var pos = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().First();
                var inflClass = services.GetInstance<IMoInflClassFactory>().Create();
                pos.InflectionClassesOC.Add(inflClass);
                inflClass.Name.set_String(cache.DefaultAnalWs, "zzclass");
                var entry = services.GetInstance<ILexEntryRepository>().GetObject(seed.Main);
                var kind = services.GetInstance<ILexEntryTypeRepository>().GetObject(seed.VariantType);
                var variant = entry.CreateVariantEntryAndBackRef(kind, TsStringUtils.MakeString("zzsuf", cache.DefaultVernWs)).OwnerOfClass<ILexEntry>();
                affixVariant = variant.Guid;
                var form = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                variant.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                form.Form.set_String(cache.DefaultVernWs, "zzsuf");
                form.InflectionClassesRC.Add(inflClass);
            });
            new FwDataProjectLoader().Save(cache);
        }
        var file = NewFile(seed, affixVariant);
        Assert.Contains("zzclass", File.ReadAllText(file), StringComparison.Ordinal);

        var outcome = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportCreateShape, outcome.Refusal!.Code);
        Assert.Contains("inflection classes", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AVariantEntryIsStagedAppliedAndReadsBackAsTheFile() => RoundTrips(seed => seed.Variant);

    [Fact]
    public void AComplexFormWithOnlyTheFieldsTheHelpShowsIsStagedWithoutRefusals()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Complex, document =>
        {
            Ref(document)["complex-entry-types"] = null;
            Ref(document)["hide-minor-entry"] = null;
            Ref(document)["show-complex-forms-in"] = null;
        });

        var staged = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(0, staged.Value!.RefusalCount);
    }

    private static RecordObject Copy(RecordObject item)
    {
        var copy = new RecordObject { Guid = Guid.NewGuid(), Class = item.Class };
        foreach (var (name, value) in item.Fields) copy[name] = value;
        return copy;
    }

    private static RecordList ListOf(RecordDocument d, string field) => (RecordList)d.Data[field]!;

    /// <summary>Two more senses, the second of them on a second analysis of its own.</summary>
    internal static void AddSensesAndAnalysis(RecordDocument d)
    {
        var first = (RecordObject)((RecordList)d.Data["senses"]!).Items[0];
        var analysis = (RecordObject)((RecordList)d.Data["morpho-syntax-analyses"]!).Items[0];
        var other = Copy(analysis);
        ((RecordList)d.Data["morpho-syntax-analyses"]!).Add(other);
        foreach (var gloss in new[] { "zzsecond", "zzthird" })
        {
            var sense = Copy(first);
            sense["gloss"] = new RecordAlternatives().Add("en", new RecordScalar(gloss));
            if (gloss == "zzsecond")
                sense["morpho-syntax-analysis"] = new RecordScalar(((RecordScalar)first["morpho-syntax-analysis"]!).Text
                    .Replace(analysis.Guid!.Value.ToString("D"), other.Guid!.Value.ToString("D"), StringComparison.Ordinal));
            ((RecordList)d.Data["senses"]!).Add(sense);
        }
    }

    /// <summary>A second link like the first, to the variant entry instead of the main entry.</summary>
    private static Action<RecordDocument> AddComplexFormRefTo(Seed seed) => d =>
    {
        AddComplexFormRef(d);
        var second = (RecordObject)((RecordList)d.Data["entry-refs"]!).Items[1];
        foreach (var field in new[] { "component-lexemes", "primary-lexemes", "show-complex-forms-in" })
        {
            if (second[field] is not RecordList names) continue;
            var other = new RecordList();
            foreach (var name in names.Items.OfType<RecordScalar>())
                other.Add(new RecordScalar(name.Text.Replace("zzword", "zzvar", StringComparison.Ordinal)
                    .Replace(seed.Main.ToString("D"), seed.Variant.ToString("D"), StringComparison.Ordinal)));
            second[field] = other;
        }
    };

    private static void AddComplexFormRef(RecordDocument d)
    {
        var second = Copy(Ref(d));
        second["summary"] = new RecordAlternatives().Add("fr", new RecordScalar("zzsecondref"));
        ((RecordList)d.Data["entry-refs"]!).Add(second);
    }

    [Theory]
    [InlineData("senses")]
    [InlineData("entry-refs")]
    public void EveryItemOfAnOrderedListOfANewEntryIsAppliedInFileOrder(string list)
    {
        var seed = Seeded();
        var file = NewFile(seed, list == "senses" ? seed.Main : seed.Complex, list == "senses" ? AddSensesAndAnalysis : AddComplexFormRefTo(seed));
        var created = RecordFileReader.Read(File.ReadAllText(file), Exported(new FwDataProjectLoader().LoadCache(seed.Project), seed.Main).Schema.Schema,
            default).Document!.Data.Guid!.Value;
        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.Empty(dryRun.Value!.Refusals);

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        if (list == "senses")
        {
            Assert.Equal(["zzglossnew", "zzsecond", "zzthird"],
                entry.SensesOS.Select(sense => sense.Gloss.get_String(reopened.DefaultAnalWs).Text));
            Assert.Equal(2, entry.MorphoSyntaxAnalysesOC.Count);
        }
        else
        {
            Assert.Equal([null, "zzsecondref"], entry.EntryRefsOS
                .Select(reference => reference.Summary.get_String(reopened.DefaultVernWs).Text));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedMiddleSenseLeavesTheNextOneAfterTheLastSenseThatIsMade(bool createItself)
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Main, AddSensesAndAnalysis);
        Guid created, middle;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var document = RecordFileReader.Read(File.ReadAllText(file), Exported(cache, seed.Main).Schema.Schema, default).Document!;
            created = document.Data.Guid!.Value;
            middle = ((RecordObject)((RecordList)document.Data["senses"]!).Items[1]).Guid!.Value;
        }
        using var probing = RecordImportCommand.ScratchProbe.Set(operation =>
        {
            if (createItself ? operation.EntityId?.ToGuid() == middle
                    : operation.After?.GetRawText().Contains("zzsecond", StringComparison.Ordinal) == true)
                throw new InvalidOperationException("refused for the test");
        });

        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);
        Assert.Contains("refused for the test", Assert.Single(dryRun.Value!.Refusals).Reason, StringComparison.Ordinal);
        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        Assert.Equal(["zzglossnew", "zzthird"],
            entry.SensesOS.Select(sense => sense.Gloss.get_String(reopened.DefaultAnalWs).Text));
    }

    [Fact]
    public void ASecondLinkToTheSameComponentRefusesTheNewEntryWhole()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Complex, AddComplexFormRef);

        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        Assert.Equal(RefusalCodes.RecordImportCreateShape, dryRun.Refusal!.Code);
        Assert.Contains("already has a complex-form link to this component", dryRun.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoLinksOfOneFileOnAnExistingEntryStageOnlyTheFirst()
    {
        var seed = Seeded();
        var plain = AddPlainEntry(seed, MoMorphTypeTags.kguidMorphStem);
        var file = LinkFile(seed, plain, seed.Main, twice: true);

        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        Assert.Contains("already has a complex-form link", Assert.Single(dryRun.Value!.Refusals).Reason, StringComparison.Ordinal);
        Assert.True(dryRun.Value.OperationCount > 0);
    }

    [Fact]
    public void ALinkMadeAfterTheStageIsNotMadeASecondTime()
    {
        var seed = Seeded();
        var plain = AddPlainEntry(seed, MoMorphTypeTags.kguidMorphStem);
        var file = LinkFile(seed, plain, seed.Main);
        Assert.True(RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person).Succeeded);
        DraftRationale.Author(seed.Project, DraftName, "Add a link", "The record file adds a complex-form link.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        using (var lease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
                var link = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
                entries.GetObject(plain).EntryRefsOS.Add(link);
                link.RefType = LexEntryRefTags.krtComplexForm;
                link.ComponentLexemesRS.Add(entries.GetObject(seed.Main));
            });
            new FwDataProjectLoader().Save(cache);
        }

        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);

        Assert.False(dryRun.Succeeded);
        Assert.Contains("already has a complex-form link to this component", dryRun.Refusal!.Message, StringComparison.Ordinal);
    }

    /// <summary>A new entry with a form of the given morph type and nothing else.</summary>
    private static Guid AddPlainEntry(Seed seed, Guid morphType)
    {
        Guid plain = default;
        using var lease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            plain = entry.Guid;
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(morphType);
            form.Form.set_String(cache.DefaultVernWs, "zzplain");
        });
        new FwDataProjectLoader().Save(cache);
        return plain;
    }

    /// <summary>The entry's export plus a copy of the seed's complex-form link to the component.</summary>
    private string LinkFile(Seed seed, Guid entry, Guid component, Action<RecordObject>? edit = null, bool twice = false)
    {
        using var cache = new FwDataProjectLoader().LoadCache(seed.Project);
        var (schema, document) = Exported(cache, entry);
        var link = Ref(Exported(cache, seed.Complex).Document);
        link.Guid = Guid.NewGuid();
        edit?.Invoke(link);
        var refs = document.Data["entry-refs"] as RecordList ?? new RecordList();
        refs.Add(link);
        if (twice) refs.Add(Copy(link));
        document.Data["entry-refs"] = refs;
        // Only the links of the added item name an object by "guid=" followed by the seed's main entry.
        var lines = RecordFileWriter.Write(document, schema.Schema).Split('\n');
        var from = Array.FindIndex(lines, line => line.Contains(link.Guid!.Value.ToString("D"), StringComparison.Ordinal));
        for (var index = from + 1; index < lines.Length; index++)
            lines[index] = lines[index].Replace("guid=" + seed.Main.ToString("D") + "}", "guid=" + component.ToString("D") + "}", StringComparison.Ordinal);
        var file = Path.Combine(_folder, "link.md");
        File.WriteAllText(file, string.Join('\n', lines));
        return file;
    }

    [Fact]
    public void AComplexFormLinkAddedToAnExistingEntryIsAppliedAndReadsBackAsTheFile()
    {
        var seed = Seeded();
        var plain = AddPlainEntry(seed, MoMorphTypeTags.kguidMorphStem);
        var file = LinkFile(seed, plain, seed.Main);

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(plain).Text!, schema, exporter));
    }

    [Theory]
    [InlineData("root", "not a root")]
    [InlineData("self", "not the entry itself")]
    [InlineData("loop", "cycle")]
    [InlineData("no-component", "at least one component")]
    [InlineData("there", "already has a complex-form link")]
    public void ALinkAnExistingEntryCannotTakeIsRefused(string shape, string reason)
    {
        var seed = Seeded();
        var plain = AddPlainEntry(seed, shape == "root" ? MoMorphTypeTags.kguidMorphRoot : MoMorphTypeTags.kguidMorphStem);
        var file = shape switch
        {
            "self" => LinkFile(seed, plain, plain),
            "loop" => LinkFile(seed, seed.Main, seed.Complex),
            "there" => LinkFile(seed, seed.Complex, seed.Variant),
            "no-component" => LinkFile(seed, plain, seed.Main, link => link["component-lexemes"] = null),
            _ => LinkFile(seed, plain, seed.Main),
        };

        var outcome = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains(reason, Assert.Single(outcome.Value!.Refusals).Reason, StringComparison.Ordinal);
        Assert.Equal(0, outcome.Value.OperationCount);
    }

    /// <summary>An example with no text cannot be created, so the entry would be made without it.</summary>
    internal static void AddARefusedExample(RecordDocument d)
    {
        var example = new RecordObject { Guid = Guid.NewGuid(), Class = "LexExampleSentence" };
        example["example"] = new RecordAlternatives().Add("fr", new RecordScalar(""));
        Sense(d)["examples"] = new RecordList().Add(example);
    }

    [Fact]
    public void ANewEntryWithARefusedPartIsNamedIncompleteByTheDryRunTheStageAndTheProposal()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Main, AddARefusedExample);

        var dry = RecordImportCommand.Run(new(seed.Project, file), TestActors.Person).Value!;
        var staged = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var shown = ProposalCommands.Show(new(seed.Project, Version, staged.Value!.ProposalId!), TestActors.Person).Value!;

        var named = Assert.Single(dry.Incomplete!.First);
        Assert.Equal((1, "new.md", 1), (dry.Incomplete.Count, named.Path, named.Refused));
        Assert.Equal(["senses"], named.Missing!);
        Assert.Equal(1, staged.Value.Incomplete!.Count);
        var reviewed = Assert.Single(shown.RecordImportIncomplete!.First);
        Assert.Equal((1, "new.md", 1), (shown.RecordImportIncomplete.Count, reviewed.Path, reviewed.Refused));
        Assert.Null(reviewed.Missing);
    }

    [Fact]
    public void ANewEntryStagedWholeIsNotNamedIncomplete()
    {
        var seed = Seeded();

        var dry = RecordImportCommand.Run(new(seed.Project, NewFile(seed, seed.Main)), TestActors.Person).Value!;

        Assert.Null(dry.Incomplete);
    }

    /// <summary>A donor entry with two alternate forms: the first restricted, the second not.</summary>
    private static Guid AddEntryWithAlternates(Seed seed, bool affix)
    {
        Guid donor = default;
        using var lease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var phonemeSet = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
            if (phonemeSet is null)
            {
                phonemeSet = services.GetInstance<IPhPhonemeSetFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(phonemeSet);
            }
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            phonemeSet.PhonemesOC.Add(phoneme);
            var code = services.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(cache.DefaultVernWs, "a");
            var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ _ a", cache.DefaultVernWs);
            var category = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            donor = entry.Guid;
            var morph = services.GetInstance<IMoMorphTypeRepository>()
                .GetObject(affix ? MoMorphTypeTags.kguidMorphSuffix : MoMorphTypeTags.kguidMorphStem);
            IMoForm Make(string text)
            {
                IMoForm form = affix ? services.GetInstance<IMoAffixAllomorphFactory>().Create()
                    : services.GetInstance<IMoStemAllomorphFactory>().Create();
                if (entry.LexemeFormOA is null) entry.LexemeFormOA = form; else entry.AlternateFormsOS.Add(form);
                form.MorphTypeRA = morph;
                form.Form.set_String(cache.DefaultVernWs, text);
                return form;
            }
            Make("zzbase");
            var restricted = Make("zzfirst");
            Make("zzlast");
            if (affix)
            {
                var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
                category.InflectionClassesOC.Add(inflectionClass);
                inflectionClass.Name.set_String(cache.DefaultAnalWs, "zzclass");
                var allomorph = (IMoAffixAllomorph)restricted;
                allomorph.PhoneEnvRC.Add(environment);
                allomorph.InflectionClassesRC.Add(inflectionClass);
            }
            else
            {
                var stemName = services.GetInstance<IMoStemNameFactory>().Create();
                category.StemNamesOC.Add(stemName);
                stemName.Name.set_String(cache.DefaultAnalWs, "zzstemname");
                var allomorph = (IMoStemAllomorph)restricted;
                allomorph.PhoneEnvRC.Add(environment);
                allomorph.StemNameRA = stemName;
            }
            IMoMorphSynAnalysis msa;
            if (affix)
            {
                var inflectional = services.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(inflectional);
                inflectional.PartOfSpeechRA = category;
                msa = inflectional;
            }
            else
            {
                var stem = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(stem);
                stem.PartOfSpeechRA = category;
                msa = stem;
            }
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzdonor");
        });
        new FwDataProjectLoader().Save(cache);
        return donor;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheAlternateFormsOfANewEntryAreAppliedInFileOrderAndReadBackAsTheFile(bool affix)
    {
        var seed = Seeded();
        var file = NewFile(seed, AddEntryWithAlternates(seed, affix), document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zznewbase");
        });
        Guid created;
        using (var readCache = new FwDataProjectLoader().LoadCache(seed.Project))
            created = RecordFileReader.Read(File.ReadAllText(file), Exported(readCache, seed.Main).Schema.Schema, default)
                .Document!.Data.Guid!.Value;
        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Assert.Empty(dryRun.Value!.Refusals!);

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        Assert.Equal(["zzfirst", "zzlast"], entry.AlternateFormsOS.Select(form => form.Form.get_String(reopened.DefaultVernWs).Text));
        if (affix)
        {
            var first = Assert.IsAssignableFrom<IMoAffixAllomorph>(entry.AlternateFormsOS[0]);
            Assert.Equal(["/ _ a"], first.PhoneEnvRC.Select(env => env.StringRepresentation.Text));
            Assert.Equal(["zzclass"], first.InflectionClassesRC.Select(item => item.Name.get_String(reopened.DefaultAnalWs).Text));
        }
        else
        {
            var first = Assert.IsAssignableFrom<IMoStemAllomorph>(entry.AlternateFormsOS[0]);
            Assert.Equal(["/ _ a"], first.PhoneEnvRC.Select(env => env.StringRepresentation.Text));
            Assert.Equal("zzstemname", first.StemNameRA.Name.get_String(reopened.DefaultAnalWs).Text);
        }
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
    }

    [Fact]
    public void AlternateFormsAddedToAnExistingEntryAreAppliedAndReadBackAsTheFile()
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix: false);
        var plain = AddPlainEntry(seed, MoMorphTypeTags.kguidMorphStem);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, plain);
            // The stem name fits only an entry with that stem category, which the plain entry lacks.
            var forms = new RecordList();
            foreach (var item in ((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items.OfType<RecordObject>())
            {
                var copy = Copy(item);
                copy["stem-name"] = null;
                forms.Add(copy);
            }
            document.Data["allomorphs"] = forms;
            file = Path.Combine(_folder, "alternates.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(plain);
        Assert.Equal(["zzfirst", "zzlast"], entry.AlternateFormsOS.Select(form => form.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(["/ _ a"], ((IMoStemAllomorph)entry.AlternateFormsOS[0]).PhoneEnvRC.Select(env => env.StringRepresentation.Text));
        var regenerated = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, regenerated);
        Assert.Equal(Normalized(File.ReadAllText(file), regenerated, exporter), Normalized(exporter.Export(plain).Text!, regenerated, exporter));
    }

    [Fact]
    public void AlternateFormsAddedToAnExistingAffixEntryKeepOrderClassesAndEnvironments()
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix: true);
        Guid target;
        string file;
        using (var cacheLease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, cacheLease))
        {
            target = default;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var category = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                    .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                target = entry.Guid;
                var form = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                form.Form.set_String(cache.DefaultVernWs, "zztarget");
                var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = category;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, "zztargetgloss");
            });
            new FwDataProjectLoader().Save(cache);
        }
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, target);
            var forms = new RecordList();
            foreach (var item in ((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items.OfType<RecordObject>())
                forms.Add(Copy(item));
            document.Data["allomorphs"] = forms;
            file = Path.Combine(_folder, "affix-alternates.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(target);
        Assert.Equal(["zzfirst", "zzlast"], entry.AlternateFormsOS.Select(form => form.Form.get_String(reopened.DefaultVernWs).Text));
        var first = Assert.IsAssignableFrom<IMoAffixAllomorph>(entry.AlternateFormsOS[0]);
        Assert.Equal(["/ _ a"], first.PhoneEnvRC.Select(env => env.StringRepresentation.Text));
        Assert.Equal(["zzclass"], first.InflectionClassesRC.Select(item => item.Name.get_String(reopened.DefaultAnalWs).Text));
        var regenerated = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, regenerated);
        Assert.Equal(Normalized(File.ReadAllText(file), regenerated, exporter), Normalized(exporter.Export(target).Text!, regenerated, exporter));
    }

    [Fact]
    public void ARestrictedAlternateInsertedBeforeAnExistingUnrestrictedOneKeepsOrder()
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix: false);
        Guid target;
        using (var cacheLease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, cacheLease))
        {
            target = default;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var morph = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                target = entry.Guid;
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = morph;
                lexeme.Form.set_String(cache.DefaultVernWs, "zzstem");
                var existing = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(existing);
                existing.MorphTypeRA = morph;
                existing.Form.set_String(cache.DefaultVernWs, "zzlast");
            });
            new FwDataProjectLoader().Save(cache);
        }
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, target);
            var existing = ((RecordList)document.Data["allomorphs"]!).Items[0];
            var restricted = Copy((RecordObject)((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items[0]);
            restricted["stem-name"] = null;
            var forms = new RecordList();
            forms.Add(restricted);
            forms.Add(existing);
            document.Data["allomorphs"] = forms;
            file = Path.Combine(_folder, "insert-before.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(target);
        Assert.Equal(["zzfirst", "zzlast"], entry.AlternateFormsOS.Select(form => form.Form.get_String(reopened.DefaultVernWs).Text));
        var regenerated = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, regenerated);
        Assert.Equal(Normalized(File.ReadAllText(file), regenerated, exporter), Normalized(exporter.Export(target).Text!, regenerated, exporter));
    }

    [Theory]
    [InlineData("missing-env")]
    [InlineData("shadowed")]
    [InlineData("wrong-kind")]
    [InlineData("no-morph-type")]
    public void AnInvalidAlternateFormOnAnExistingEntryIsRefused(string kind)
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix: kind == "wrong-kind");
        var plain = AddPlainEntry(seed, MoMorphTypeTags.kguidMorphStem);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, plain);
            var donorForms = ((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items.OfType<RecordObject>().ToList();
            var forms = new RecordList();
            if (kind == "shadowed")
            {
                var restricted = Copy(donorForms[0]);
                restricted["stem-name"] = null;
                forms.Add(Copy(donorForms[1]));
                forms.Add(restricted);
            }
            else
            {
                var copy = Copy(donorForms[0]);
                copy["stem-name"] = null;
                copy["inflection-classes"] = null;
                if (kind == "missing-env")
                    copy["phone-env"] = new RecordList().Add(new RecordScalar($"[missing](/env/missing){{.name .nostyle guid={Guid.NewGuid():D}}}"));
                if (kind == "no-morph-type")
                    copy["morph-type"] = null;
                forms.Add(copy);
            }
            document.Data["allomorphs"] = forms;
            file = Path.Combine(_folder, $"bad-alt-{kind}.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var outcome = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.NotEmpty(outcome.Value!.Refusals!);
        var expected = kind == "missing-env" ? RefusalCodes.RecordImportChangeRefused : RefusalCodes.RecordImportNotExecutable;
        Assert.All(outcome.Value.Refusals!, refusal => Assert.Equal(expected, refusal.Code));
        if (kind == "missing-env")
            Assert.Contains("UnknownReference", outcome.Value.Refusals![0].Reason, StringComparison.Ordinal);
        if (kind == "shadowed")
            Assert.Contains("never be selected", outcome.Value.Refusals![0].Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "empty")]
    [InlineData(false, "non-vern")]
    [InlineData(true, "empty")]
    [InlineData(true, "non-vern")]
    public void AnAlternateWithEmptyOrNonVernacularFormDoesNotCrash(bool affix, string shape)
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix);
        Guid target;
        using (var cacheLease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, cacheLease))
        {
            target = default;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var category = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                    .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                target = entry.Guid;
                var morph = services.GetInstance<IMoMorphTypeRepository>()
                    .GetObject(affix ? MoMorphTypeTags.kguidMorphSuffix : MoMorphTypeTags.kguidMorphStem);
                IMoForm form = affix ? services.GetInstance<IMoAffixAllomorphFactory>().Create()
                    : services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = morph;
                form.Form.set_String(cache.DefaultVernWs, "zztarget");
                if (affix)
                {
                    var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = category;
                    var sense = services.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(sense);
                    sense.MorphoSyntaxAnalysisRA = msa;
                    sense.Gloss.set_String(cache.DefaultAnalWs, "zztargetgloss");
                }
            });
            new FwDataProjectLoader().Save(cache);
        }
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, target);
            var copy = Copy((RecordObject)((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items[1]);
            copy["form"] = shape == "empty"
                ? new RecordAlternatives().Add(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id, new RecordScalar(""))
                : new RecordAlternatives().Add("en", new RecordScalar("zzanal"));
            // Guard against a project whose default analysis ws is also vernacular.
            if (shape == "non-vern" && cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Any(ws => ws.Id == "en"))
                copy["form"] = new RecordAlternatives().Add("fr", new RecordScalar("zzanal"));
            document.Data["allomorphs"] = new RecordList().Add(copy);
            file = Path.Combine(_folder, $"empty-alt-{affix}-{shape}.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var outcome = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        if (!affix)
        {
            var refusal = Assert.Single(outcome.Value!.Refusals!);
            Assert.Equal(RefusalCodes.RecordImportNotExecutable, refusal.Code);
        }
        else
        {
            Assert.Empty(outcome.Value!.Refusals!);
            StageFinalizeApply(seed.Project, file);
            using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
            var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(target);
            Assert.Equal("∅", entry.AlternateFormsOS[0].Form.get_String(reopened.DefaultVernWs).Text);
        }
    }

    [Fact]
    public void AnInvalidAlternateOnANewEntryNamesTheEntryIncomplete()
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix: true);
        var file = NewFile(seed, AddEntryWithAlternates(seed, affix: false), document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zznewbase");
            using var cache = new FwDataProjectLoader().LoadCache(seed.Project);
            var bad = Copy((RecordObject)((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items[1]);
            ((RecordList)document.Data["allomorphs"]!).Add(bad);
        });

        var dry = RecordImportCommand.Run(new(seed.Project, file), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal(1, dry.Value!.Incomplete!.Count);
        var staged = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.Incomplete!.Count);
    }

    [Fact]
    public void AFolderImportWithAlternateFormsAppliesAndRoundTrips()
    {
        var seed = Seeded();
        var donor = AddEntryWithAlternates(seed, affix: false);
        var existing = AddPlainEntry(seed, MoMorphTypeTags.kguidMorphStem);
        var dir = Path.Combine(_folder, "batch");
        Directory.CreateDirectory(dir);
        var createdFile = NewFile(seed, donor, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzdirnew");
        }, name: Path.Combine("batch", "a-new.fw.md"));
        string existingFile;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, existing);
            var forms = new RecordList();
            foreach (var item in ((RecordList)Exported(cache, donor).Document.Data["allomorphs"]!).Items.OfType<RecordObject>())
            {
                var copy = Copy(item);
                copy["stem-name"] = null;
                forms.Add(copy);
            }
            document.Data["allomorphs"] = forms;
            existingFile = Path.Combine(dir, "b-existing.fw.md");
            File.WriteAllText(existingFile, RecordFileWriter.Write(document, schema.Schema));
        }

        var staged = RecordImportCommand.Run(new(seed.Project, null, DraftName, DirPath: dir), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(0, staged.Value!.RefusalCount);
        DraftRationale.Author(seed.Project, DraftName, "Import alternates", "Stage new and existing entries with alternate forms.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        var created = RecordFileReader.Read(File.ReadAllText(createdFile), schemaAfter.Schema, default).Document!.Data.Guid!.Value;
        Assert.Equal(["zzfirst", "zzlast"], reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created)
            .AlternateFormsOS.Select(form => form.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(["zzfirst", "zzlast"], reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(existing)
            .AlternateFormsOS.Select(form => form.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(Normalized(File.ReadAllText(createdFile), schemaAfter, exporter), Normalized(exporter.Export(created).Text!, schemaAfter, exporter));
        Assert.Equal(Normalized(File.ReadAllText(existingFile), schemaAfter, exporter), Normalized(exporter.Export(existing).Text!, schemaAfter, exporter));
    }

    private static RecordObject Form(RecordDocument d) => (RecordObject)d.Data["lexeme-form"]!;

    private static RecordObject Sense(RecordDocument d) => (RecordObject)((RecordList)d.Data["senses"]!).Items[0];

    private static RecordObject Msa(RecordDocument d) => (RecordObject)((RecordList)d.Data["morpho-syntax-analyses"]!).Items[0];

    private static RecordObject Ref(RecordDocument d) => (RecordObject)((RecordList)d.Data["entry-refs"]!).Items[0];

    public static TheoryData<string> Shapes() => new()
    {
        "no-form", "no-morph-type", "no-form-text", "no-sense", "no-gloss", "no-sense-msa", "no-msa-category",
        "variant-with-sense", "variant-no-type", "variant-no-component", "variant-two-components", "complex-no-component"
    };

    private static Action<RecordDocument> Break(string shape) => shape switch
    {
        "no-form" => d => d.Data["lexeme-form"] = null,
        "no-morph-type" => d => Form(d)["morph-type"] = null,
        "no-form-text" => d => Form(d)["form"] = null,
        "no-sense" => d => d.Data["senses"] = null,
        "no-gloss" => d => Sense(d)["gloss"] = null,
        "no-sense-msa" => d => Sense(d)["morpho-syntax-analysis"] = null,
        "no-msa-category" => d => Msa(d)["part-of-speech"] = null,
        "variant-with-sense" => d =>
        {
            var sense = new RecordObject { Guid = Guid.NewGuid() };
            sense["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zzextra"));
            d.Data["senses"] = new RecordList().Add(sense);
        },
        "variant-no-type" => d => Ref(d)["variant-entry-types"] = null,
        "variant-no-component" => d => Ref(d)["component-lexemes"] = null,
        "variant-two-components" => d =>
        {
            var components = (RecordList)Ref(d)["component-lexemes"]!;
            components.Add(components.Items[0]);
        },
        "complex-no-component" => d => Ref(d)["component-lexemes"] = null,
        _ => _ => { },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void ACreateThatIsNotTheShapeFieldWorksMakesIsRefusedWholeAndMakesNoDraft(string shape)
    {
        var seed = Seeded();
        var template = shape.StartsWith("variant", StringComparison.Ordinal) ? seed.Variant
            : shape.StartsWith("complex", StringComparison.Ordinal) ? seed.Complex : seed.Main;
        var file = NewFile(seed, template, Break(shape));

        var outcome = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);

        Assert.False(outcome.Succeeded, shape);
        Assert.Equal(RefusalCodes.RecordImportCreateShape, outcome.Refusal!.Code);
        Assert.Contains("FieldWorks", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, ProposalCommands.List(new(seed.Project, Version)).Value?.Proposals.Count ?? 0);
        Assert.Equal(RefusalCodes.RecordImportCreateShape, RecordImportCommand.Run(new(seed.Project, file), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void AComplexFormIsStagedAppliedAndReadsBackAsTheFile()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Complex, document => Ref(document)["show-complex-forms-in"] = Ref(document)["primary-lexemes"]);
        var created = RecordFileReader.Read(File.ReadAllText(file), Exported(new FwDataProjectLoader().LoadCache(seed.Project), seed.Main).Schema.Schema,
            default).Document!.Data.Guid!.Value;

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
    }

    [Fact]
    public void AComplexFormWithNoTypesIsStagedAppliedAndReadsBackAsTheFile()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Complex, document => Ref(document)["complex-entry-types"] = null);
        var created = RecordFileReader.Read(File.ReadAllText(file), Exported(new FwDataProjectLoader().LoadCache(seed.Project), seed.Main).Schema.Schema,
            default).Document!.Data.Guid!.Value;

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
    }

    [Fact]
    public void ADryRunReportsTheHomographNumbersTheNewEntryChanges()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Main);
        Assert.True(RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person).Succeeded);
        DraftRationale.Author(seed.Project, DraftName, "Create an entry", "The record file describes a new entry.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);

        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var previews = dryRun.Value!.Effects.Where(effect => effect.Preview is not null).Select(effect => effect.Preview!.Value.GetRawText()).ToList();
        var numbers = Assert.Single(previews, text => text.Contains("homographNumbers", StringComparison.Ordinal));
        JsonAssert.HasMember(numbers, "isThisEntry", true);
        JsonAssert.HasMember(numbers, "isThisEntry", false);
        Assert.Contains("existing entry", numbers, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOwnedObjectWhoseGuidTheProjectHasRefusesTheWholeCreate()
    {
        var seed = Seeded();
        Guid taken;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
            taken = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0].Guid;
        var file = NewFile(seed, seed.Main);
        var text = File.ReadAllText(file);
        var schema = Exported(new FwDataProjectLoader().LoadCache(seed.Project), seed.Main);
        var read = RecordFileReader.Read(text, schema.Schema.Schema, default);
        File.WriteAllText(file, text.Replace(Sense(read.Document!).Guid!.Value.ToString("D"), taken.ToString("D"), StringComparison.OrdinalIgnoreCase));

        var outcome = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportCreateShape, outcome.Refusal!.Code);
        Assert.Contains("GuidInUse", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AComputedFieldOnACreateIsRefusedWholeAsComputed()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Main, document => document.Data["head-word"] = new RecordScalar("zzword"));

        var outcome = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.RecordImportCreateComputedField, outcome.Refusal!.Code);
    }

    [Fact]
    public void AnEditFileThatAddsASenseWithAGlossAndAnAnalysisLinkLowersAndApplies()
    {
        var seed = Seeded();
        string file;
        Guid sense = Guid.NewGuid();
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var added = new RecordObject { Guid = sense };
            added["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zzsecond"));
            added["morpho-syntax-analysis"] = ((RecordObject)((RecordList)document.Data["senses"]!).Items[0])["morpho-syntax-analysis"];
            ((RecordList)document.Data["senses"]!).Add(added);
            file = Path.Combine(_folder, "edit.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var dry = RecordImportCommand.Run(new(seed.Project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.True(dry.Value!.RefusalCount == 0, string.Join("; ", dry.Value.Refusals?.Select(row => row.Code + " " + row.Field + " " + row.Reason) ?? []));
        Assert.True(dry.Value.OperationCount >= 1, dry.Value.OperationCount.ToString());
        StageFinalizeApply(seed.Project, file);
        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var added2 = reopened.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(sense);
        Assert.Equal("zzsecond", added2.Gloss.get_String(reopened.DefaultAnalWs).Text);
        Assert.NotNull(added2.MorphoSyntaxAnalysisRA);
    }

    [Theory]
    [InlineData("new-sense")]
    [InlineData("changed-sense")]
    public void ASenseThatUsesAnAnalysisAddedToAnExistingEntryImportsAndApplies(string shape)
    {
        var seed = Seeded();
        var sense = Guid.NewGuid();
        var analysis = Guid.NewGuid();
        var file = EditMain(seed, "analysis-order.md", (_, document) =>
        {
            var link = AddAnalysis(document, analysis);
            if (shape == "new-sense")
                ((RecordList)document.Data["senses"]!).Add(NewSense(sense, "zzsecond", link));
            else
            {
                sense = Sense(document).Guid!.Value;
                Sense(document)["morpho-syntax-analysis"] = link;
            }
        });

        AssertNothingRefused(seed, file);
        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        Assert.Equal(analysis, reopened.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(sense).MorphoSyntaxAnalysisRA.Guid);
    }

    [Theory]
    [InlineData("allomorph")]
    [InlineData("example")]
    public void AnAllomorphOrExampleAddedWithANewAnalysisAndSenseImports(string part)
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        var file = EditMain(seed, "analysis-and-" + part + ".md", (cache, document) =>
        {
            var sense = NewSense(Guid.NewGuid(), "zzsecond", AddAnalysis(document, Guid.NewGuid()));
            ((RecordList)document.Data["senses"]!).Add(sense);
            if (part == "allomorph")
            {
                var form = Copy((RecordObject)document.Data["lexeme-form"]!);
                var ws = ((RecordAlternatives)form["form"]!).Items.First().Key;
                form["form"] = new RecordAlternatives().Add(ws, new RecordScalar("zzalt"));
                document.Data["allomorphs"] = new RecordList().Add(form);
                return;
            }
            var donorDocument = Exported(cache, donor).Document;
            foreach (var ws in donorDocument.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var example = Copy((RecordObject)((RecordList)Sense(donorDocument)["examples"]!).Items[0]);
            if (example["translations"] is RecordList translations)
            {
                var copies = new RecordList();
                foreach (var translation in translations.Items.OfType<RecordObject>()) copies.Add(Copy(translation));
                example["translations"] = copies;
            }
            sense["examples"] = new RecordList().Add(example);
        });

        AssertNothingRefused(seed, file);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("another-new-sense")]
    public void ASenseThatNamesNoAnalysisIsStillRefused(string named)
    {
        var seed = Seeded();
        var other = Guid.NewGuid();
        var file = EditMain(seed, "no-analysis.md", (_, document) =>
        {
            var first = (RecordScalar)Sense(document)["morpho-syntax-analysis"]!;
            var held = ((RecordObject)((RecordList)document.Data["morpho-syntax-analyses"]!).Items[0]).Guid!.Value;
            if (named == "another-new-sense")
                ((RecordList)document.Data["senses"]!).Add(NewSense(other, "zzother", first));
            var wrong = new RecordScalar(first.Text.Replace(held.ToString("D"), other.ToString("D"), StringComparison.Ordinal));
            ((RecordList)document.Data["senses"]!).Add(NewSense(Guid.NewGuid(), "zzsecond", wrong));
        });

        var dry = RecordImportCommand.Run(new(seed.Project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal(RefusalCodes.RecordImportChangeRefused, Assert.Single(dry.Value!.Refusals!).Code);
    }

    /// <summary>The main entry's export with one edit, as a file.</summary>
    private string EditMain(Seed seed, string name, Action<LcmCache, RecordDocument> edit)
    {
        using var cache = new FwDataProjectLoader().LoadCache(seed.Project);
        var (schema, document) = Exported(cache, seed.Main);
        edit(cache, document);
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        return file;
    }

    /// <summary>Adds a copy of the entry's analysis under <c>guid</c> and returns a link to it.</summary>
    private static RecordScalar AddAnalysis(RecordDocument document, Guid guid)
    {
        var analyses = (RecordList)document.Data["morpho-syntax-analyses"]!;
        var held = (RecordObject)analyses.Items[0];
        var added = Copy(held);
        added.Guid = guid;
        analyses.Add(added);
        return new RecordScalar(((RecordScalar)Sense(document)["morpho-syntax-analysis"]!).Text
            .Replace(held.Guid!.Value.ToString("D"), guid.ToString("D"), StringComparison.Ordinal));
    }

    private static RecordObject NewSense(Guid guid, string gloss, RecordScalar analysis)
    {
        var sense = new RecordObject { Guid = guid };
        sense["gloss"] = new RecordAlternatives().Add("en", new RecordScalar(gloss));
        sense["morpho-syntax-analysis"] = analysis;
        return sense;
    }

    private static void AssertNothingRefused(Seed seed, string file)
    {
        var dry = RecordImportCommand.Run(new(seed.Project, file, null, null, Limit: 25), TestActors.Person);

        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.True(dry.Value!.RefusalCount == 0,
            string.Join("; ", dry.Value.Refusals?.Select(row => row.Code + " " + row.Field + " " + row.Reason) ?? []));
    }

    private static Guid AddEntryWithExamples(Seed seed, bool withTranslation = true, bool rich = false)
    {
        Guid donor = default;
        using var lease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var pos = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            donor = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "zzexbase");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzexgloss");
            var first = services.GetInstance<ILexExampleSentenceFactory>().Create();
            sense.ExamplesOS.Add(first);
            if (rich)
            {
                var bldr = TsStringUtils.MakeStrBldr();
                bldr.Replace(0, 0, "zzfirst ", StyleUtils.CharStyleTextProps(null, cache.DefaultVernWs));
                bldr.Replace(bldr.Length, bldr.Length, "bold", StyleUtils.CharStyleTextProps("Emphasis", cache.DefaultVernWs));
                first.Example.set_String(cache.DefaultVernWs, bldr.GetString());
            }
            else
            {
                first.Example.set_String(cache.DefaultVernWs, "zzfirst example");
            }
            first.Reference = TsStringUtils.MakeString("Text 1:1", cache.DefaultVernWs);
            if (withTranslation)
            {
                var freeType = services.GetInstance<ICmPossibilityRepository>().GetObject(CmPossibilityTags.kguidTranFreeTranslation);
                var tr = services.GetInstance<ICmTranslationFactory>().Create(first, freeType);
                tr.Translation.set_String(cache.DefaultAnalWs, "zzfirst translation");
            }
            var second = services.GetInstance<ILexExampleSentenceFactory>().Create();
            sense.ExamplesOS.Add(second);
            second.Example.set_String(cache.DefaultVernWs, "zzsecond example");
            if (withTranslation)
            {
                var litType = services.GetInstance<ICmPossibilityRepository>().GetObject(CmPossibilityTags.kguidTranLiteralTranslation);
                var tr2 = services.GetInstance<ICmTranslationFactory>().Create(second, litType);
                tr2.Translation.set_String(cache.DefaultAnalWs, "zzsecond literal");
            }
        });
        new FwDataProjectLoader().Save(cache);
        return donor;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExamplesOnANewEntryAreAppliedInFileOrderAndReadBackAsTheFile(bool rich)
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed, withTranslation: true, rich: rich);
        var file = NewFile(seed, donor, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zznewex");
        });
        Guid created;
        using (var readCache = new FwDataProjectLoader().LoadCache(seed.Project))
            created = RecordFileReader.Read(File.ReadAllText(file), Exported(readCache, seed.Main).Schema.Schema, default)
                .Document!.Data.Guid!.Value;
        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Assert.Empty(dryRun.Value!.Refusals!);

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        var examples = entry.SensesOS[0].ExamplesOS;
        Assert.Equal(2, examples.Count);
        Assert.Equal(rich ? "zzfirst bold" : "zzfirst example", examples[0].Example.get_String(reopened.DefaultVernWs).Text);
        Assert.Equal("Text 1:1", examples[0].Reference.Text);
        Assert.Equal("zzfirst translation", examples[0].TranslationsOC.Single().Translation.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("zzsecond example", examples[1].Example.get_String(reopened.DefaultVernWs).Text);
        Assert.Equal("zzsecond literal", examples[1].TranslationsOC.Single().Translation.get_String(reopened.DefaultAnalWs).Text);
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
    }

    [Fact]
    public void ExamplesAddedToAnExistingSenseKeepOrderAndReadBackAsTheFile()
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor).Document;
            foreach (var ws in donorDoc.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var examples = new RecordList();
            foreach (var item in ((RecordList)Sense(donorDoc)["examples"]!).Items.OfType<RecordObject>())
            {
                var copy = Copy(item);
                if (copy["translations"] is RecordList trs)
                {
                    var copiedTrs = new RecordList();
                    foreach (var tr in trs.Items.OfType<RecordObject>()) copiedTrs.Add(Copy(tr));
                    copy["translations"] = copiedTrs;
                }
                examples.Add(copy);
            }
            Sense(document)["examples"] = examples;
            file = Path.Combine(_folder, "examples.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var sense = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0];
        Assert.Equal(["zzfirst example", "zzsecond example"],
            sense.ExamplesOS.Select(ex => ex.Example.get_String(reopened.DefaultVernWs).Text));
        var regenerated = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, regenerated);
        Assert.Equal(Normalized(File.ReadAllText(file), regenerated, exporter), Normalized(exporter.Export(seed.Main).Text!, regenerated, exporter));
    }

    [Fact]
    public void AnExampleInsertedBeforeAnExistingOneKeepsOrderAndReadBack()
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed, withTranslation: false);
        using (var lease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var sense = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0];
                var existing = cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create();
                sense.ExamplesOS.Add(existing);
                existing.Example.set_String(cache.DefaultVernWs, "zzexisting");
            });
            new FwDataProjectLoader().Save(cache);
        }
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var existing = ((RecordList)Sense(document)["examples"]!).Items[0];
            var added = Copy((RecordObject)((RecordList)Sense(Exported(cache, donor).Document)["examples"]!).Items[0]);
            Sense(document)["examples"] = new RecordList().Add(added).Add(existing);
            file = Path.Combine(_folder, "insert-example.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var senseAfter = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0];
        Assert.Equal(["zzfirst example", "zzexisting"],
            senseAfter.ExamplesOS.Select(ex => ex.Example.get_String(reopened.DefaultVernWs).Text));
        var regenerated = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, regenerated);
        Assert.Equal(Normalized(File.ReadAllText(file), regenerated, exporter), Normalized(exporter.Export(seed.Main).Text!, regenerated, exporter));
    }

    [Fact]
    public void ANewSenseWithAnExampleAddedToAnExistingEntryAppliesAndRoundTrips()
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        string file;
        var senseGuid = Guid.NewGuid();
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var addedSense = new RecordObject { Guid = senseGuid };
            addedSense["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zznew"));
            addedSense["morpho-syntax-analysis"] = Sense(document)["morpho-syntax-analysis"];
            var donorDoc = Exported(cache, donor).Document;
            foreach (var ws in donorDoc.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var ex = Copy((RecordObject)((RecordList)Sense(donorDoc)["examples"]!).Items[0]);
            if (ex["translations"] is RecordList trs)
            {
                var copiedTrs = new RecordList();
                foreach (var tr in trs.Items.OfType<RecordObject>()) copiedTrs.Add(Copy(tr));
                ex["translations"] = copiedTrs;
            }
            addedSense["examples"] = new RecordList().Add(ex);
            ((RecordList)document.Data["senses"]!).Add(addedSense);
            file = Path.Combine(_folder, "new-sense-example.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var sense = reopened.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseGuid);
        Assert.Equal("zzfirst example", sense.ExamplesOS.Single().Example.get_String(reopened.DefaultVernWs).Text);
        Assert.Equal("zzfirst translation", sense.ExamplesOS.Single().TranslationsOC.Single().Translation.get_String(reopened.DefaultAnalWs).Text);
        var regenerated = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, regenerated);
        Assert.Equal(Normalized(File.ReadAllText(file), regenerated, exporter), Normalized(exporter.Export(seed.Main).Text!, regenerated, exporter));
    }

    [Theory]
    [InlineData("empty-example")]
    [InlineData("empty-translation")]
    [InlineData("no-translation-type")]
    [InlineData("unknown-ws")]
    public void AnInvalidExampleOnAnExistingSenseIsRefused(string kind)
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var copy = Copy((RecordObject)((RecordList)Sense(Exported(cache, donor).Document)["examples"]!).Items[0]);
            var tr = Copy((RecordObject)((RecordList)copy["translations"]!).Items[0]);
            copy["translations"] = new RecordList().Add(tr);
            switch (kind)
            {
                case "empty-example":
                    copy["example"] = new RecordAlternatives().Add(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id, new RecordScalar(""));
                    break;
                case "empty-translation":
                    tr["translation"] = new RecordAlternatives().Add("en", new RecordScalar(""));
                    break;
                case "no-translation-type":
                    tr["type"] = null;
                    break;
                case "unknown-ws":
                    copy["example"] = new RecordAlternatives().Add("zz-x-nope", new RecordScalar("zzbad"));
                    break;
            }
            Sense(document)["examples"] = new RecordList().Add(copy);
            file = Path.Combine(_folder, $"bad-example-{kind}.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var outcome = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        if (kind == "unknown-ws")
        {
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.RecordImportPlanRefused, outcome.Refusal!.Code);
            Assert.Contains("UnknownWritingSystem", outcome.Refusal.Message, StringComparison.Ordinal);
            return;
        }
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var refusal = Assert.Single(outcome.Value!.Refusals!);
        Assert.Equal(RefusalCodes.RecordImportNotExecutable, refusal.Code);
    }

    [Fact]
    public void AFolderImportWithExamplesAppliesAndRoundTrips()
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        var dir = Path.Combine(_folder, "ex-batch");
        Directory.CreateDirectory(dir);
        var createdFile = NewFile(seed, donor, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzdirex");
        }, name: Path.Combine("ex-batch", "a-new.fw.md"));
        string existingFile;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor).Document;
            foreach (var ws in donorDoc.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var examples = new RecordList();
            foreach (var item in ((RecordList)Sense(donorDoc)["examples"]!).Items.OfType<RecordObject>())
            {
                var copy = Copy(item);
                if (copy["translations"] is RecordList trs)
                {
                    var copiedTrs = new RecordList();
                    foreach (var tr in trs.Items.OfType<RecordObject>()) copiedTrs.Add(Copy(tr));
                    copy["translations"] = copiedTrs;
                }
                examples.Add(copy);
            }
            Sense(document)["examples"] = examples;
            existingFile = Path.Combine(dir, "b-existing.fw.md");
            File.WriteAllText(existingFile, RecordFileWriter.Write(document, schema.Schema));
        }

        var staged = RecordImportCommand.Run(new(seed.Project, null, DraftName, DirPath: dir), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(0, staged.Value!.RefusalCount);
        DraftRationale.Author(seed.Project, DraftName, "Import examples", "Stage new and existing entries with example sentences.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        var created = RecordFileReader.Read(File.ReadAllText(createdFile), schemaAfter.Schema, default).Document!.Data.Guid!.Value;
        Assert.Equal(Normalized(File.ReadAllText(createdFile), schemaAfter, exporter), Normalized(exporter.Export(created).Text!, schemaAfter, exporter));
        Assert.Equal(Normalized(File.ReadAllText(existingFile), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    [Fact]
    public void RichReferenceBackTranslationAndDoNotPublishInKeepDependenciesAndRoundTrip()
    {
        var seed = Seeded();
        Guid donor = default;
        Guid pub = default;
        using (var lease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var pos = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                    .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");
                var pubList = cache.LangProject.LexDbOA.PublicationTypesOA
                    ??= services.GetInstance<ICmPossibilityListFactory>().Create();
                var publication = services.GetInstance<ICmPossibilityFactory>().Create();
                pubList.PossibilitiesOS.Add(publication);
                publication.Name.set_String(cache.DefaultAnalWs, "zzpub");
                pub = publication.Guid;
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                donor = entry.Guid;
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                form.Form.set_String(cache.DefaultVernWs, "zzrichbase");
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, "zzrichgloss");
                var example = services.GetInstance<ILexExampleSentenceFactory>().Create();
                sense.ExamplesOS.Add(example);
                example.Example.set_String(cache.DefaultVernWs, "zzrichex");
                var refBldr = TsStringUtils.MakeStrBldr();
                refBldr.Replace(0, 0, "Ref ", StyleUtils.CharStyleTextProps(null, cache.DefaultVernWs));
                refBldr.Replace(refBldr.Length, refBldr.Length, "1", StyleUtils.CharStyleTextProps("Emphasis", cache.DefaultVernWs));
                example.Reference = refBldr.GetString();
                example.DoNotPublishInRC.Add(publication);
                var backType = services.GetInstance<ICmPossibilityRepository>().GetObject(CmPossibilityTags.kguidTranBackTranslation);
                var tr = services.GetInstance<ICmTranslationFactory>().Create(example, backType);
                var trBldr = TsStringUtils.MakeStrBldr();
                trBldr.Replace(0, 0, "zzback ", StyleUtils.CharStyleTextProps(null, cache.DefaultAnalWs));
                trBldr.Replace(trBldr.Length, trBldr.Length, "bold", StyleUtils.CharStyleTextProps("Emphasis", cache.DefaultAnalWs));
                tr.Translation.set_String(cache.DefaultAnalWs, trBldr.GetString());
            });
            new FwDataProjectLoader().Save(cache);
        }

        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor).Document;
            foreach (var ws in donorDoc.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var copy = Copy((RecordObject)((RecordList)Sense(donorDoc)["examples"]!).Items[0]);
            var trCopy = Copy((RecordObject)((RecordList)copy["translations"]!).Items[0]);
            copy["translations"] = new RecordList().Add(trCopy);
            Sense(document)["examples"] = new RecordList().Add(copy);
            file = Path.Combine(_folder, "rich-ex-dnp.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));

            // Check the lowered addRefDoNotPublishIn explicitly depends on createExamples.
            var plan = new ProjectRecordImporter(new ProjectRecordExporter(cache, schema))
                .Plan(File.ReadAllText(file), new CatalogWritableFields(schema));
            var lowered = new RecordChangeSetLowerer(schema, new RecordWritableFields(schema)).Lower(cache, plan);
            var createOp = Assert.Single(lowered.Operations, op => op.Kind == "lexical/lexSense/createExamples");
            var dnpOp = Assert.Single(lowered.Operations, op => op.Kind == "lexical/lexExampleSentence/addRefDoNotPublishIn");
            Assert.Contains(dnpOp.DependsOn, dep => dep.OperationId == createOp.OperationId);
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var ex = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0].ExamplesOS.Single();
        Assert.Equal("Ref 1", ex.Reference.Text);
        Assert.Contains(ex.DoNotPublishInRC, item => item.Guid == pub);
        Assert.Equal("zzback bold", ex.TranslationsOC.Single().Translation.get_String(reopened.DefaultAnalWs).Text);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        Assert.Equal(Normalized(File.ReadAllText(file), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    [Fact]
    public void ATranslationWithANonTranslationPossibilityTypeIsRefused()
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().AllInstances().First();
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor).Document;
            var copy = Copy((RecordObject)((RecordList)Sense(donorDoc)["examples"]!).Items[0]);
            var tr = Copy((RecordObject)((RecordList)copy["translations"]!).Items[0]);
            tr["type"] = new RecordScalar($"[zznoun](/list/pos/zznoun){{.name .nostyle guid={pos.Guid:D}}}");
            copy["translations"] = new RecordList().Add(tr);
            Sense(document)["examples"] = new RecordList().Add(copy);
            file = Path.Combine(_folder, "bad-tr-type.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var outcome = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var refusal = Assert.Single(outcome.Value!.Refusals!);
        Assert.Equal(RefusalCodes.RecordImportNotExecutable, refusal.Code);
    }

    [Fact]
    public void AFolderImportIsolatesAnIncompleteExampleFileFromAValidOne()
    {
        var seed = Seeded();
        var donor = AddEntryWithExamples(seed);
        var dir = Path.Combine(_folder, "ex-isolated");
        Directory.CreateDirectory(dir);
        var goodFile = NewFile(seed, donor, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzgoodex");
        }, name: Path.Combine("ex-isolated", "a-good.fw.md"));
        NewFile(seed, seed.Main, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzbadex");
            AddARefusedExample(document);
        }, name: Path.Combine("ex-isolated", "b-bad.fw.md"));

        var staged = RecordImportCommand.Run(new(seed.Project, null, DraftName, DirPath: dir), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.RefusalCount);
        Assert.Equal(1, staged.Value.Incomplete!.Count);
        DraftRationale.Author(seed.Project, DraftName, "Import examples", "Stage one whole and one incomplete entry.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        var goodId = RecordFileReader.Read(File.ReadAllText(goodFile), schemaAfter.Schema, default).Document!.Data.Guid!.Value;
        Assert.Equal(Normalized(File.ReadAllText(goodFile), schemaAfter, exporter), Normalized(exporter.Export(goodId).Text!, schemaAfter, exporter));
    }

    private sealed record EtymPronDonor(Guid Entry, Guid Lang1, Guid Lang2, Guid Location, Guid Publication);

    private static EtymPronDonor AddEntryWithEtymologiesAndPronunciations(Seed seed)
    {
        EtymPronDonor result = default!;
        using var lease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var pos = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");

            var langList = cache.LangProject.LexDbOA.LanguagesOA
                ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var lang1 = services.GetInstance<ICmPossibilityFactory>().Create();
            langList.PossibilitiesOS.Add(lang1);
            lang1.Name.set_String(cache.DefaultAnalWs, "Latin");
            var lang2 = services.GetInstance<ICmPossibilityFactory>().Create();
            langList.PossibilitiesOS.Add(lang2);
            lang2.Name.set_String(cache.DefaultAnalWs, "Greek");

            var locList = cache.LangProject.LocationsOA
                ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            locList.ItemClsid = cache.MetaDataCacheAccessor.GetClassId("CmLocation");
            var location = services.GetInstance<ICmLocationFactory>().Create();
            locList.PossibilitiesOS.Add(location);
            location.Name.set_String(cache.DefaultAnalWs, "North");

            var pubList = cache.LangProject.LexDbOA.PublicationTypesOA
                ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var pub = services.GetInstance<ICmPossibilityFactory>().Create();
            pubList.PossibilitiesOS.Add(pub);
            pub.Name.set_String(cache.DefaultAnalWs, "zzpub");

            var entry = services.GetInstance<ILexEntryFactory>().Create();
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "zzepbase");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzepgloss");

            var etym1 = services.GetInstance<ILexEtymologyFactory>().Create();
            entry.EtymologyOS.Add(etym1);
            etym1.Form.set_String(cache.DefaultVernWs, "verbum");
            etym1.Gloss.set_String(cache.DefaultAnalWs, "word");
            etym1.LanguageRS.Add(lang1);
            etym1.LanguageRS.Add(lang2);
            etym1.LanguageNotes.set_String(cache.DefaultAnalWs, "via Romance");
            etym1.Comment.set_String(cache.DefaultAnalWs, "following note");
            etym1.PrecComment.set_String(cache.DefaultAnalWs, "from");
            etym1.Note.set_String(cache.DefaultAnalWs, "etym note");
            etym1.Bibliography.set_String(cache.DefaultAnalWs, "OED");

            var etym2 = services.GetInstance<ILexEtymologyFactory>().Create();
            entry.EtymologyOS.Add(etym2);
            etym2.Form.set_String(cache.DefaultVernWs, "logos");
            etym2.Gloss.set_String(cache.DefaultAnalWs, "speech");
            etym2.LanguageRS.Add(lang2);

            var pron1 = services.GetInstance<ILexPronunciationFactory>().Create();
            entry.PronunciationsOS.Add(pron1);
            pron1.Form.set_String(cache.DefaultVernWs, "zz.first");
            pron1.CVPattern = TsStringUtils.MakeString("CVC", cache.DefaultAnalWs);
            pron1.Tone = TsStringUtils.MakeString("H", cache.DefaultVernWs);
            pron1.LocationRA = location;
            pron1.DoNotPublishInRC.Add(pub);

            var pron2 = services.GetInstance<ILexPronunciationFactory>().Create();
            entry.PronunciationsOS.Add(pron2);
            pron2.Form.set_String(cache.DefaultVernWs, "zz.second");
            pron2.CVPattern = TsStringUtils.MakeString("CV", cache.DefaultAnalWs);

            result = new(entry.Guid, lang1.Guid, lang2.Guid, location.Guid, pub.Guid);
        });
        new FwDataProjectLoader().Save(cache);
        return result;
    }

    private static RecordList CopyObjectList(RecordList source)
    {
        var copy = new RecordList();
        foreach (var item in source.Items.OfType<RecordObject>())
            copy.Add(Copy(item));
        return copy;
    }

    private static void MergeWritingSystems(RecordDocument target, RecordDocument donor)
    {
        foreach (var ws in donor.WritingSystems)
            if (target.WritingSystems.All(item => item.Key != ws.Key))
                target.WritingSystems.Add(ws);
        target.WritingSystems.Sort((left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
    }

    private static void SetRichEtymForm(RecordObject etym) =>
        etym["form"] = new RecordAlternatives().Add("fr", new RecordScalar("ver[bum]{ws=en}"));

    [Fact]
    public void EtymologiesAndPronunciationsOnANewEntryApplyInFileOrderAndRoundTrip()
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        var file = NewFile(seed, donor.Entry, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zznewep");
        });
        Guid created;
        using (var readCache = new FwDataProjectLoader().LoadCache(seed.Project))
            created = RecordFileReader.Read(File.ReadAllText(file), Exported(readCache, seed.Main).Schema.Schema, default)
                .Document!.Data.Guid!.Value;
        var dryRun = RecordImportCommand.Run(new(seed.Project, file, Limit: 100), TestActors.Person);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Assert.Empty(dryRun.Value!.Refusals!);

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        Assert.Equal(["verbum", "logos"], entry.EtymologyOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(["word", "speech"], entry.EtymologyOS.Select(item => item.Gloss.get_String(reopened.DefaultAnalWs).Text));
        Assert.Equal([donor.Lang1, donor.Lang2], entry.EtymologyOS[0].LanguageRS.Select(item => item.Guid));
        Assert.Equal("via Romance", entry.EtymologyOS[0].LanguageNotes.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("following note", entry.EtymologyOS[0].Comment.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("from", entry.EtymologyOS[0].PrecComment.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("etym note", entry.EtymologyOS[0].Note.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("OED", entry.EtymologyOS[0].Bibliography.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal(["zz.first", "zz.second"], entry.PronunciationsOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal("CVC", entry.PronunciationsOS[0].CVPattern.Text);
        Assert.Equal("H", entry.PronunciationsOS[0].Tone.Text);
        Assert.Equal(donor.Location, entry.PronunciationsOS[0].LocationRA.Guid);
        Assert.Equal([donor.Publication], entry.PronunciationsOS[0].DoNotPublishInRC.Select(item => item.Guid));
        var schema = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schema);
        Assert.Equal(Normalized(File.ReadAllText(file), schema, exporter), Normalized(exporter.Export(created).Text!, schema, exporter));
    }

    [Fact]
    public void EtymologiesAndPronunciationsAddedToAnExistingEntryKeepOrderDependenciesAndRoundTrip()
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor.Entry).Document;
            MergeWritingSystems(document, donorDoc);
            document.Data["etymology"] = CopyObjectList((RecordList)donorDoc.Data["etymology"]!);
            document.Data["pronunciations"] = CopyObjectList((RecordList)donorDoc.Data["pronunciations"]!);
            file = Path.Combine(_folder, "etym-pron-existing.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));

            var plan = new ProjectRecordImporter(new ProjectRecordExporter(cache, schema))
                .Plan(File.ReadAllText(file), new CatalogWritableFields(schema));
            var lowered = new RecordChangeSetLowerer(schema, new RecordWritableFields(schema)).Lower(cache, plan);
            var etymCreates = lowered.Operations.Where(op => op.Kind == "lexical/lexEntry/createEtymology").ToArray();
            var pronCreates = lowered.Operations.Where(op => op.Kind == "lexical/lexEntry/createPronunciations").ToArray();
            Assert.Equal(2, etymCreates.Length);
            Assert.Equal(2, pronCreates.Length);
            var firstEtymId = etymCreates[0].EntityId!.Value;
            foreach (var op in lowered.Operations.Where(op => op.Target == firstEtymId))
                Assert.Contains(op.DependsOn, dep => dep.OperationId == etymCreates[0].OperationId);
            var firstPronId = pronCreates[0].EntityId!.Value;
            foreach (var op in lowered.Operations.Where(op => op.Target == firstPronId))
                Assert.Contains(op.DependsOn, dep => dep.OperationId == pronCreates[0].OperationId);
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main);
        Assert.Equal(["verbum", "logos"], entry.EtymologyOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal([donor.Lang1, donor.Lang2], entry.EtymologyOS[0].LanguageRS.Select(item => item.Guid));
        Assert.Equal(["zz.first", "zz.second"], entry.PronunciationsOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(donor.Location, entry.PronunciationsOS[0].LocationRA.Guid);
        Assert.Equal([donor.Publication], entry.PronunciationsOS[0].DoNotPublishInRC.Select(item => item.Guid));
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        Assert.Equal(Normalized(File.ReadAllText(file), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    [Fact]
    public void EtymologyAndPronunciationInsertedBeforeExistingOnesKeepOrderAndRoundTrip()
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        using (var lease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main);
                var existingEtym = cache.ServiceLocator.GetInstance<ILexEtymologyFactory>().Create();
                entry.EtymologyOS.Add(existingEtym);
                existingEtym.Form.set_String(cache.DefaultVernWs, "existing-etym");
                var existingPron = cache.ServiceLocator.GetInstance<ILexPronunciationFactory>().Create();
                entry.PronunciationsOS.Add(existingPron);
                existingPron.Form.set_String(cache.DefaultVernWs, "existing-pron");
            });
            new FwDataProjectLoader().Save(cache);
        }
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor.Entry).Document;
            MergeWritingSystems(document, donorDoc);
            var existingEtym = ((RecordList)document.Data["etymology"]!).Items[0];
            var addedEtym = Copy((RecordObject)((RecordList)donorDoc.Data["etymology"]!).Items[0]);
            document.Data["etymology"] = new RecordList().Add(addedEtym).Add(existingEtym);
            var existingPron = ((RecordList)document.Data["pronunciations"]!).Items[0];
            var addedPron = Copy((RecordObject)((RecordList)donorDoc.Data["pronunciations"]!).Items[0]);
            document.Data["pronunciations"] = new RecordList().Add(addedPron).Add(existingPron);
            file = Path.Combine(_folder, "insert-etym-pron.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entryAfter = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main);
        Assert.Equal(["verbum", "existing-etym"],
            entryAfter.EtymologyOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(["zz.first", "existing-pron"],
            entryAfter.PronunciationsOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        Assert.Equal(Normalized(File.ReadAllText(file), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    [Theory]
    [InlineData("unknown-ws")]
    [InlineData("missing-language")]
    [InlineData("missing-location")]
    [InlineData("wrong-location-class")]
    [InlineData("rich-etym-form")]
    public void AnInvalidEtymologyOrPronunciationIsRefused(string kind)
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor.Entry).Document;
            MergeWritingSystems(document, donorDoc);
            var etym = Copy((RecordObject)((RecordList)donorDoc.Data["etymology"]!).Items[0]);
            var pron = Copy((RecordObject)((RecordList)donorDoc.Data["pronunciations"]!).Items[0]);
            switch (kind)
            {
                case "unknown-ws":
                    etym["form"] = new RecordAlternatives().Add("zz-x-nope", new RecordScalar("zzbad"));
                    document.Data["etymology"] = new RecordList().Add(etym);
                    break;
                case "missing-language":
                    etym["language"] = new RecordList().Add(new RecordScalar($"[Missing](/list/lang/missing){{.name .nostyle guid={Guid.NewGuid():D}}}"));
                    document.Data["etymology"] = new RecordList().Add(etym);
                    break;
                case "missing-location":
                    pron["location"] = new RecordScalar($"[Missing](/list/loc/missing){{.name .nostyle guid={Guid.NewGuid():D}}}");
                    document.Data["pronunciations"] = new RecordList().Add(pron);
                    break;
                case "wrong-location-class":
                    pron["location"] = new RecordScalar($"[Latin](/list/lang/latin){{.name .nostyle guid={donor.Lang1:D}}}");
                    document.Data["pronunciations"] = new RecordList().Add(pron);
                    break;
                case "rich-etym-form":
                    SetRichEtymForm(etym);
                    document.Data["etymology"] = new RecordList().Add(etym);
                    break;
            }
            file = Path.Combine(_folder, $"bad-etym-pron-{kind}.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var outcome = RecordImportCommand.Run(new(seed.Project, file, Limit: 25), TestActors.Person);

        if (kind == "unknown-ws")
        {
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.RecordImportPlanRefused, outcome.Refusal!.Code);
            Assert.Contains("UnknownWritingSystem", outcome.Refusal.Message, StringComparison.Ordinal);
            return;
        }
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var refusal = Assert.Single(outcome.Value!.Refusals!);
        if (kind is "missing-language" or "missing-location" or "wrong-location-class")
            Assert.Equal(RefusalCodes.RecordImportChangeRefused, refusal.Code);
        else
            Assert.Equal(RefusalCodes.RecordImportFieldUncovered, refusal.Code);
    }

    [Fact]
    public void ANewEntryWithARefusedEtymologyIsNamedIncompleteByTheDryRunTheStageAndTheProposal()
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        var file = NewFile(seed, donor.Entry, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzincetym");
            SetRichEtymForm((RecordObject)((RecordList)document.Data["etymology"]!).Items[0]);
            document.Data["pronunciations"] = null;
        });

        var dry = RecordImportCommand.Run(new(seed.Project, file), TestActors.Person).Value!;
        var staged = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var shown = ProposalCommands.Show(new(seed.Project, Version, staged.Value!.ProposalId!), TestActors.Person).Value!;

        var named = Assert.Single(dry.Incomplete!.First);
        Assert.Equal((1, "new.md", 1), (dry.Incomplete.Count, named.Path, named.Refused));
        Assert.Equal(["etymology"], named.Missing!);
        Assert.Equal(1, staged.Value.Incomplete!.Count);
        var reviewed = Assert.Single(shown.RecordImportIncomplete!.First);
        Assert.Equal((1, "new.md", 1), (shown.RecordImportIncomplete.Count, reviewed.Path, reviewed.Refused));
        Assert.Null(reviewed.Missing);
    }

    [Fact]
    public void ARefusedFirstEtymologyLeavesNoStaleLowererStateForASecondValidOne()
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        var file = NewFile(seed, donor.Entry, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzrecoveretym");
            SetRichEtymForm((RecordObject)((RecordList)document.Data["etymology"]!).Items[0]);
            document.Data["pronunciations"] = null;
        });
        Guid created;
        using (var readCache = new FwDataProjectLoader().LoadCache(seed.Project))
            created = RecordFileReader.Read(File.ReadAllText(file), Exported(readCache, seed.Main).Schema.Schema, default)
                .Document!.Data.Guid!.Value;

        var dry = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Single(dry.Value!.Refusals!);
        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        Assert.Equal(["logos"], entry.EtymologyOS.Select(item => item.Form.get_String(reopened.DefaultVernWs).Text));
        Assert.Equal(["speech"], entry.EtymologyOS.Select(item => item.Gloss.get_String(reopened.DefaultAnalWs).Text));
    }

    [Fact]
    public void AFolderImportWithEtymologiesAndPronunciationsAppliesRoundTripsAndIsolatesInvalidFiles()
    {
        var seed = Seeded();
        var donor = AddEntryWithEtymologiesAndPronunciations(seed);
        var dir = Path.Combine(_folder, "ep-batch");
        Directory.CreateDirectory(dir);
        var createdFile = NewFile(seed, donor.Entry, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzdirep");
        }, name: Path.Combine("ep-batch", "a-new.fw.md"));
        string existingFile;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            var donorDoc = Exported(cache, donor.Entry).Document;
            MergeWritingSystems(document, donorDoc);
            document.Data["etymology"] = CopyObjectList((RecordList)donorDoc.Data["etymology"]!);
            document.Data["pronunciations"] = CopyObjectList((RecordList)donorDoc.Data["pronunciations"]!);
            existingFile = Path.Combine(dir, "b-existing.fw.md");
            File.WriteAllText(existingFile, RecordFileWriter.Write(document, schema.Schema));
        }
        NewFile(seed, donor.Entry, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzbadep");
            var etym = (RecordObject)((RecordList)document.Data["etymology"]!).Items[0];
            etym["form"] = new RecordAlternatives().Add("zz-x-nope", new RecordScalar("zzbad"));
        }, name: Path.Combine("ep-batch", "c-bad.fw.md"));

        var staged = RecordImportCommand.Run(new(seed.Project, null, DraftName, DirPath: dir), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(1, staged.Value!.RefusalCount);
        DraftRationale.Author(seed.Project, DraftName, "Import etymologies and pronunciations",
            "Stage valid new and existing entries while isolating one invalid file.");
        var finalized = DraftRationale.Finalize(new(seed.Project, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(seed.Project, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new(seed.Project, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        var created = RecordFileReader.Read(File.ReadAllText(createdFile), schemaAfter.Schema, default).Document!.Data.Guid!.Value;
        Assert.Equal(Normalized(File.ReadAllText(createdFile), schemaAfter, exporter), Normalized(exporter.Export(created).Text!, schemaAfter, exporter));
        Assert.Equal(Normalized(File.ReadAllText(existingFile), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    private static Guid AddEntryWithSubsenses(Seed seed)
    {
        Guid donor = default;
        using var lease = ProjectApplyLease.TryAcquire(seed.Project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var pos = services.GetInstance<IPartOfSpeechRepository>().AllInstances()
                .First(item => item.Name.get_String(cache.DefaultAnalWs).Text == "zznoun");
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            donor = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "zzsubbase");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(cache.DefaultAnalWs, "zzparent");
            var first = services.GetInstance<ILexSenseFactory>().Create();
            sense.SensesOS.Add(first);
            first.MorphoSyntaxAnalysisRA = msa;
            first.Gloss.set_String(cache.DefaultAnalWs, "zzsubone");
            first.Definition.set_String(cache.DefaultAnalWs, "zzdefone");
            var example = services.GetInstance<ILexExampleSentenceFactory>().Create();
            first.ExamplesOS.Add(example);
            example.Example.set_String(cache.DefaultVernWs, "zzsubex");
            var nested = services.GetInstance<ILexSenseFactory>().Create();
            first.SensesOS.Add(nested);
            nested.MorphoSyntaxAnalysisRA = msa;
            nested.Gloss.set_String(cache.DefaultAnalWs, "zzsubnested");
            var second = services.GetInstance<ILexSenseFactory>().Create();
            sense.SensesOS.Add(second);
            second.MorphoSyntaxAnalysisRA = msa;
            second.Gloss.set_String(cache.DefaultAnalWs, "zzsubtwo");
        });
        new FwDataProjectLoader().Save(cache);
        return donor;
    }

    [Fact]
    public void ANewEntryWithSubsensesAndNestedSubsenseRoundTrips()
    {
        var seed = Seeded();
        var donor = AddEntryWithSubsenses(seed);
        var file = NewFile(seed, donor, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zznewsub");
        });
        Guid created;
        using (var readCache = new FwDataProjectLoader().LoadCache(seed.Project))
            created = RecordFileReader.Read(File.ReadAllText(file), Exported(readCache, seed.Main).Schema.Schema, default)
                .Document!.Data.Guid!.Value;

        var dry = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.True(dry.Value!.RefusalCount == 0,
            string.Join("; ", dry.Value.Refusals?.Select(r => $"{r.Code} {r.Field} {r.Reason}") ?? []));

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var entry = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(created);
        var top = Assert.Single(entry.SensesOS);
        Assert.Equal(["zzsubone", "zzsubtwo"], top.SensesOS.Select(s => s.Gloss.get_String(reopened.DefaultAnalWs).Text));
        Assert.Equal("zzdefone", top.SensesOS[0].Definition.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal(entry.MorphoSyntaxAnalysesOC.First().Guid, top.SensesOS[0].MorphoSyntaxAnalysisRA.Guid);
        Assert.Equal("zzsubex", Assert.Single(top.SensesOS[0].ExamplesOS).Example.get_String(reopened.DefaultVernWs).Text);
        var nested = Assert.Single(top.SensesOS[0].SensesOS);
        Assert.Equal("zzsubnested", nested.Gloss.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal(entry.MorphoSyntaxAnalysesOC.First().Guid, nested.MorphoSyntaxAnalysisRA.Guid);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        Assert.Equal(Normalized(File.ReadAllText(file), schemaAfter, exporter), Normalized(exporter.Export(created).Text!, schemaAfter, exporter));
    }

    [Fact]
    public void AnExistingSenseGainsOrderedSubsensesAndNestedSubsenseAndRoundTrips()
    {
        var seed = Seeded();
        var donor = AddEntryWithSubsenses(seed);
        Guid existingSub = default;
        using (var lease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main);
                var sub = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS[0].SensesOS.Add(sub);
                sub.MorphoSyntaxAnalysisRA = entry.SensesOS[0].MorphoSyntaxAnalysisRA;
                sub.Gloss.set_String(cache.DefaultAnalWs, "zzkept");
                existingSub = sub.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }

        var firstAdded = Guid.NewGuid();
        var nestedAdded = Guid.NewGuid();
        var secondAdded = Guid.NewGuid();
        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            foreach (var ws in Exported(cache, donor).Document.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var top = Sense(document);
            var msaRef = top["morpho-syntax-analysis"];
            var subs = (RecordList)top["senses"]!;

            var first = new RecordObject { Guid = firstAdded };
            first["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zzaddedone"));
            first["definition"] = new RecordAlternatives().Add("en", new RecordScalar("zzaddeddef"));
            first["morpho-syntax-analysis"] = msaRef;
            var ex = new RecordObject { Guid = Guid.NewGuid() };
            ex["example"] = new RecordAlternatives().Add(cache.DefaultVernWs == 0 ? "en" : cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs),
                new RecordScalar("zzaddedex"));
            first["examples"] = new RecordList().Add(ex);
            var nested = new RecordObject { Guid = nestedAdded };
            nested["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zzaddednested"));
            nested["morpho-syntax-analysis"] = msaRef;
            first["senses"] = new RecordList().Add(nested);

            var second = new RecordObject { Guid = secondAdded };
            second["gloss"] = new RecordAlternatives().Add("en", new RecordScalar("zzaddedtwo"));
            second["morpho-syntax-analysis"] = msaRef;

            subs.Add(first);
            subs.Add(second);
            file = Path.Combine(_folder, "add-subsenses.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var dry = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.True(dry.Value!.RefusalCount == 0,
            string.Join("; ", dry.Value.Refusals?.Select(r => $"{r.Code} {r.Field} {r.Reason}") ?? []));

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var topAfter = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0];
        Assert.Equal([existingSub, firstAdded, secondAdded], topAfter.SensesOS.Select(s => s.Guid));
        Assert.Equal(["zzkept", "zzaddedone", "zzaddedtwo"], topAfter.SensesOS.Select(s => s.Gloss.get_String(reopened.DefaultAnalWs).Text));
        Assert.Equal("zzaddeddef", topAfter.SensesOS[1].Definition.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("zzaddedex", Assert.Single(topAfter.SensesOS[1].ExamplesOS).Example.get_String(reopened.DefaultVernWs).Text);
        var nestedAfter = Assert.Single(topAfter.SensesOS[1].SensesOS);
        Assert.Equal(nestedAdded, nestedAfter.Guid);
        Assert.Equal("zzaddednested", nestedAfter.Gloss.get_String(reopened.DefaultAnalWs).Text);
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        Assert.Equal(Normalized(File.ReadAllText(file), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    [Fact]
    public void AnExistingSubsenseCanBeEditedAndRemovedByRecordImport()
    {
        var seed = Seeded();
        var donor = AddEntryWithSubsenses(seed);
        Guid keep = default, drop = default;
        using (var lease = ProjectApplyLease.TryAcquire(seed.Project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(seed.Project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main);
                var top = entry.SensesOS[0];
                var first = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                top.SensesOS.Add(first);
                first.MorphoSyntaxAnalysisRA = top.MorphoSyntaxAnalysisRA;
                first.Gloss.set_String(cache.DefaultAnalWs, "zzold");
                keep = first.Guid;
                var second = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                top.SensesOS.Add(second);
                second.MorphoSyntaxAnalysisRA = top.MorphoSyntaxAnalysisRA;
                second.Gloss.set_String(cache.DefaultAnalWs, "zzremove");
                drop = second.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }

        string file;
        using (var cache = new FwDataProjectLoader().LoadCache(seed.Project))
        {
            var (schema, document) = Exported(cache, seed.Main);
            foreach (var ws in Exported(cache, donor).Document.WritingSystems)
                if (document.WritingSystems.All(item => item.Key != ws.Key))
                    document.WritingSystems.Add(ws);
            var subs = (RecordList)Sense(document)["senses"]!;
            var kept = (RecordObject)subs.Items[0];
            ((RecordAlternatives)kept["gloss"]!)["en"] = new RecordScalar("zzedited");
            kept["definition"] = new RecordAlternatives().Add("en", new RecordScalar("zzediteddef"));
            var remaining = new RecordList().Add(kept);
            Sense(document)["senses"] = remaining;
            file = Path.Combine(_folder, "edit-remove-subsense.md");
            File.WriteAllText(file, RecordFileWriter.Write(document, schema.Schema));
        }

        var dry = RecordImportCommand.Run(new(seed.Project, file, Limit: 50), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.True(dry.Value!.RefusalCount == 0,
            string.Join("; ", dry.Value.Refusals?.Select(r => $"{r.Code} {r.Field} {r.Reason}") ?? []));

        StageFinalizeApply(seed.Project, file);

        using var reopened = new FwDataProjectLoader().LoadCache(seed.Project);
        var topAfter = reopened.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seed.Main).SensesOS[0];
        var only = Assert.Single(topAfter.SensesOS);
        Assert.Equal(keep, only.Guid);
        Assert.Equal("zzedited", only.Gloss.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("zzediteddef", only.Definition.get_String(reopened.DefaultAnalWs).Text);
        Assert.False(reopened.ServiceLocator.ObjectRepository.TryGetObject(drop, out _));
        var schemaAfter = ProjectRecordSchema.Generate(reopened, ProjectRecordSchema.LexiconEntryOverlay);
        var exporter = new ProjectRecordExporter(reopened, schemaAfter);
        Assert.Equal(Normalized(File.ReadAllText(file), schemaAfter, exporter), Normalized(exporter.Export(seed.Main).Text!, schemaAfter, exporter));
    }

    [Fact]
    public void ANewComplexFormRefusesItsOwnSubsenseAsAComponent()
    {
        var seed = Seeded();
        var file = NewFile(seed, seed.Complex, document =>
        {
            var form = (RecordAlternatives)Form(document)["form"]!;
            form[form.Items[0].Key] = new RecordScalar("zzselfsub");
            var top = Sense(document);
            var sub = Copy(top);
            var subGuid = Guid.NewGuid();
            sub.Guid = subGuid;
            sub["senses"] = null;
            ((RecordAlternatives)sub["gloss"]!)["en"] = new RecordScalar("zzsub");
            top["senses"] = new RecordList().Add(sub);
            var oldRef = ((RecordScalar)((RecordList)Ref(document)["component-lexemes"]!).Items[0]).Text;
            var guidStart = oldRef.IndexOf("guid=", StringComparison.Ordinal) + 5;
            var oldGuid = oldRef.Substring(guidStart, 36);
            Ref(document)["component-lexemes"] = new RecordList()
                .Add(new RecordScalar(oldRef.Replace(oldGuid, subGuid.ToString("D"), StringComparison.Ordinal)));
            Ref(document)["primary-lexemes"] = null;
        });

        var outcome = RecordImportCommand.Run(new(seed.Project, file, DraftName), TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.Refusal!.Code == RefusalCodes.RecordImportCreateShape,
            $"{outcome.Refusal.Code}: {outcome.Refusal.Message}");
        Assert.Contains("not the entry itself or one of its own senses", outcome.Refusal.Message, StringComparison.Ordinal);
    }
}
