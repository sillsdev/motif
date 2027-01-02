using SIL.Motif.Host;
using System.Globalization;
using System.Text;
using System.Xml;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>One analysis of the project's lexicon as the readings queries need it.</summary>
/// <param name="Msa">The analysis id.</param>
/// <param name="Entry">The owning entry id.</param>
/// <param name="Kind">The class of the analysis, one of <see cref="MorphKinds"/>.</param>
/// <param name="Headword">The owning entry's headword.</param>
/// <param name="MorphType">The entry's morph type by its English name; null when it has none.</param>
/// <param name="Senses">Every sense of the entry that uses the analysis, in FieldWorks order, each with its glosses by writing system.</param>
/// <param name="RootClasses">For a stem analysis with a part of speech, the names and abbreviations of that category and of every category above it; else null.</param>
/// <param name="Category">The part of speech a stem or inflectional analysis names; null when it names none or is derivational.</param>
/// <param name="FromCategory">For a derivational analysis, the part of speech it attaches to.</param>
/// <param name="ToCategory">For a derivational analysis, the part of speech it makes.</param>
/// <param name="InflectionClass">The inflection class the analysis names, as <c>From&gt;To</c> for a derivational one; null when it names none.</param>
/// <param name="IsStub">True when the owning entry is structurally a stub (no variant or complex-form reference, no sense gloss or definition, and no analysis beyond a bare stem MSA).</param>
internal readonly record struct LexiconAnalysis(string Msa, string Entry, string Kind, string Headword, string? MorphType, IReadOnlyList<LexiconSense> Senses,
    IReadOnlyList<string>? RootClasses = null, string? Category = null, string? FromCategory = null, string? ToCategory = null, string? InflectionClass = null,
    bool IsStub = false)
{
    /// <summary>The first top-level sense's gloss in one writing system; null when there is none.</summary>
    public string? FirstGlossIn(string? writingSystem) =>
        writingSystem is null ? null : Senses.FirstOrDefault(sense => sense.IsTopLevel)?.GlossIn(writingSystem);

    /// <summary>What a reading shows of this analysis.</summary>
    public MorphLexicon ToMorphLexicon() => new(true, Entry, Headword, Kind, MorphType, Category, FromCategory, ToCategory, RootClasses, Senses, IsStub: IsStub);
}

/// <summary>One part of speech of the project: its name and abbreviation, each null when the project has none in an analysis language.</summary>
internal readonly record struct LexiconCategory(string? Name, string? Abbreviation);

/// <summary>What the lexicon says about an irregular inflectional variant type (<c>LexEntryInflType</c>).</summary>
/// <param name="Name">The variant type's name in the project's analysis writing system, when set.</param>
/// <param name="GlossAppend">The string appended to the stem's gloss, when set.</param>
/// <param name="Features">The variant type's inflection features in bracketed notation (<c>[feature:value, ...]</c>), when set.</param>
internal readonly record struct LexiconInflType(string? Name, string? GlossAppend, string? Features);

/// <summary>
/// The lexicon fields the readings queries use, read by streaming the <c>.fwdata</c> XML without loading the project through LibLCM:
/// each entry's analyses and senses, each sense's gloss, and, when asked, the forms by which a person names an entry.
/// It reads the file as last saved, as the LibLCM read of a private copy did. Like LibLCM's own read it ignores FieldWorks's
/// homograph display settings, and its best analysis alternative leaves out the user-interface steps LibLCM ends with, which depend on the machine.
/// </summary>
internal sealed class FwdataLexicon
{
    /// <summary>The one model version this reader understands; a project of any other is refused by name.</summary>
    internal const string SupportedVersion = "7000072";

    // Fixed FieldWorks CmAgentTags.kguidAgentDefUser guid for LangProject.DefaultUserAgent.
    private const string DefaultUserAgentGuid = "9303883a-ad5c-4ccf-97a5-4add391f8dcb";

    private sealed class RawEntry
    {
        public string Guid = "";
        public readonly List<string> Msas = [];
        public readonly List<string> Senses = [];
        public readonly List<(string Ws, string Text)> Citation = [];
        public int Homograph;
        public string? Lexeme;
        public readonly List<string> Alternates = [];
        public readonly List<string> EntryRefs = [];
    }

    private sealed class RawEntryRef
    {
        public int RefType;
        public readonly List<string> Components = [];
    }

    private sealed class RawCategory
    {
        public string? Parent;
        public readonly List<(string Ws, string Text)> Name = [];
        public readonly List<(string Ws, string Text)> Abbreviation = [];
    }

    private sealed class RawSense
    {
        public string? Msa;
        public readonly List<(string Ws, string Text)> Gloss = [];
        public readonly List<(string Ws, string Text)> Definition = [];
        public readonly List<string> Subsenses = [];
    }

    // Every sense under the ids, at any depth, in entry order, with the number FieldWorks gives it.
    private static IEnumerable<(string Id, RawSense Sense, string Outline)> Numbered(
        List<string> ids, Dictionary<string, RawSense> senses, string prefix)
    {
        var position = 0;
        foreach (var id in ids)
        {
            if (!senses.TryGetValue(id, out var sense)) continue;
            var outline = prefix + (++position).ToString(CultureInfo.InvariantCulture);
            yield return (id, sense, outline);
            foreach (var below in Numbered(sense.Subsenses, senses, outline + ".")) yield return below;
        }
    }

    private sealed class RawForm
    {
        public readonly List<(string Ws, string Text)> Form = [];
        public string? MorphType;
        public bool IsAffix;
    }

    private sealed class RawAgent
    {
        public bool Human;
        public readonly List<(string Ws, string Text)> Name = [];
        public string? Approves;
        public string? Disapproves;
    }

    private sealed class RawWordform
    {
        public readonly List<(string Ws, string Text)> Forms = [];
        public readonly List<string> Analyses = [];
    }

    private sealed class RawAnalysis
    {
        public readonly List<string> Bundles = [];
        public readonly List<string> Evaluations = [];
    }

    private sealed class RawInflType
    {
        public readonly List<(string Ws, string Text)> Name = [];
        public readonly List<(string Ws, string Text)> GlossAppend = [];
        public string? InflFeats;
    }

    private sealed class RawFeatureSpec
    {
        public string Kind = "";
        public string? Feature;
        public string? Value;
    }

    /// <summary>Every analysis of every entry.</summary>
    public IReadOnlyList<LexiconAnalysis> Analyses { get; private init; } = [];

    /// <summary>Every part of speech of the project, subcategories included.</summary>
    public IReadOnlyList<LexiconCategory> Categories { get; private init; } = [];

    /// <summary>Every irregular inflectional variant type (<c>LexEntryInflType</c>), by guid.</summary>
    public IReadOnlyDictionary<string, LexiconInflType> InflTypes { get; private init; } =
        new Dictionary<string, LexiconInflType>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The id of every allomorph of the project, whether or not any parse carries it.</summary>
    public IReadOnlySet<string> Allomorphs { get; private init; } = new HashSet<string>();

    /// <summary>The project's analysis writing systems, the current ones first; a gloss is read in each and never borrowed from another.</summary>
    public IReadOnlyList<string> AnalysisWritingSystems { get; private init; } = [];

    /// <summary>The project's default vernacular writing system (the first current one); null when it has none.</summary>
    public string? VernacularWritingSystem { get; private init; }

    /// <summary>
    /// Every allomorph of the project with its form exactly as the file holds it in <see cref="VernacularWritingSystem"/>: no other writing system stands in, nothing is normalized or
    /// joined, and a blank form is null.
    /// </summary>
    public IReadOnlyDictionary<string, string?> ListedForms { get; private init; } = new Dictionary<string, string?>();

    /// <summary>The forms of the entries; null unless they were asked for.</summary>
    public LexiconForms? Forms { get; private init; }

    /// <summary>The written form of each allomorph, by id (parts of a multipart form joined by <c>+</c>); empty unless the forms were asked for.</summary>
    public IReadOnlyDictionary<string, string> AllomorphForms { get; private init; } = new Dictionary<string, string>();

    /// <summary>Every word (in NFC) with the <see cref="ApprovedAnalysisKey"/> strings of the analyses a person approved for it.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> ApprovedAnalyses { get; private init; } = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    /// <summary>NFD keys (via <see cref="SIL.Motif.Contract.Dispositions.WordTypeKey.Of"/>) of non-affix entries' CitationForm, LexemeForm, and non-affix AlternateForms in <c>CurVernWss</c> (including abstract entries).</summary>
    public IReadOnlySet<string> WholeEntryForms { get; private init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Reads the project file, retrying for about a second while FieldWorks has it busy or is between its two renames of a save, and once more
    /// when the file's length or time changed during the read. Throws <see cref="UnsupportedModelVersionException"/> for a model version it does not know.
    /// </summary>
    public static FwdataLexicon Read(string path, bool withForms) => Read(path, withForms, () => Thread.Sleep(50));

    /// <summary>The same read with the wait between retries supplied, so a test can free the file from inside the wait.</summary>
    internal static FwdataLexicon Read(string path, bool withForms, Action waitBeforeRetry)
    {
        var rechecked = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var before = Stamp(path);
                var lexicon = ReadOnce(path, withForms);
                if (before != Stamp(path) && !rechecked) { rechecked = true; continue; }
                return lexicon;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 20)
            {
                waitBeforeRetry();
            }
        }
    }

    private static (long Length, DateTime Written) Stamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    private static FwdataLexicon ReadOnce(string path, bool withForms)
    {
        var entries = new List<RawEntry>();
        var entryRefs = new Dictionary<string, RawEntryRef>(StringComparer.OrdinalIgnoreCase);
        var msaClass = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var senses = new Dictionary<string, RawSense>(StringComparer.OrdinalIgnoreCase);
        var forms = new Dictionary<string, RawForm>(StringComparer.OrdinalIgnoreCase);
        var affixMarks = new Dictionary<string, (string Prefix, string Postfix)>(StringComparer.OrdinalIgnoreCase);
        var morphTypeNames = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var allomorphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categories = new Dictionary<string, RawCategory>(StringComparer.OrdinalIgnoreCase);
        var stemCategory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nonBareStemMsas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stemMsaFeatures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var msaCategory = new Dictionary<string, (string? From, string? To)>(StringComparer.OrdinalIgnoreCase);
        var msaClasses = new Dictionary<string, (string? From, string? To)>(StringComparer.OrdinalIgnoreCase);
        var inflClasses = new Dictionary<string, RawCategory>(StringComparer.OrdinalIgnoreCase);
        var inflTypes = new Dictionary<string, RawInflType>(StringComparer.OrdinalIgnoreCase);
        var featStrucs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var featureSpecs = new Dictionary<string, RawFeatureSpec>(StringComparer.OrdinalIgnoreCase);
        var featureNames = new Dictionary<string, List<(string Ws, string Text)>>(StringComparer.OrdinalIgnoreCase);
        var featureValueNames = new Dictionary<string, List<(string Ws, string Text)>>(StringComparer.OrdinalIgnoreCase);
        var agents = new Dictionary<string, RawAgent>(StringComparer.OrdinalIgnoreCase);
        var wordforms = new List<RawWordform>();
        var analyses = new Dictionary<string, RawAnalysis>(StringComparer.OrdinalIgnoreCase);
        var bundles = new Dictionary<string, (string? Form, string? Msa, string? InflType)>(StringComparer.OrdinalIgnoreCase);
        var analysisWss = new List<string>();
        var allAnalysisWss = new List<string>();
        var vernacularWss = new List<string>();
        using var stream = LinkedFiles.OpenRead(path, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit, CheckCharacters = false });
        reader.MoveToContent();
        if (reader.Name != "languageproject") throw new InvalidDataException("it is not a FieldWorks project file");
        var version = reader.GetAttribute("version");
        if (version != SupportedVersion) throw new UnsupportedModelVersionException(version);
        var objectIds = withForms ? new List<Guid>() : null;
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "rt") { reader.Read(); continue; }
            var cls = reader.GetAttribute("class") ?? "";
            var guid = reader.GetAttribute("guid") ?? "";
            if (objectIds is not null && Guid.TryParse(guid, out var objectId)) objectIds.Add(objectId);
            switch (cls)
            {
                case "LexEntry":
                {
                    var entry = new RawEntry { Guid = guid };
                    Children(reader, (name, r) =>
                    {
                        if (name == "MorphoSyntaxAnalyses") Objsurs(r, entry.Msas);
                        else if (name == "Senses") Objsurs(r, entry.Senses);
                        else if (name == "CitationForm") Alternatives(r, entry.Citation);
                        else if (name == "HomographNumber") { _ = int.TryParse(r.GetAttribute("val"), NumberStyles.Integer, CultureInfo.InvariantCulture, out entry.Homograph); r.Skip(); }
                        else if (name == "LexemeForm") { var list = new List<string>(); Objsurs(r, list); entry.Lexeme = list.FirstOrDefault(); }
                        else if (name == "AlternateForms") Objsurs(r, entry.Alternates);
                        else if (name == "EntryRefs") Objsurs(r, entry.EntryRefs);
                        else r.Skip();
                    });
                    entries.Add(entry);
                    break;
                }
                case "LexEntryRef":
                {
                    var entryRef = new RawEntryRef();
                    Children(reader, (name, r) =>
                    {
                        if (name == "RefType") { if (int.TryParse(r.GetAttribute("val"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var refType)) entryRef.RefType = refType; r.Skip(); }
                        else if (name == "ComponentLexemes") Objsurs(r, entryRef.Components);
                        else r.Skip();
                    });
                    entryRefs[guid] = entryRef;
                    break;
                }
                case "LexSense":
                {
                    var sense = new RawSense();
                    Children(reader, (name, r) =>
                    {
                        if (name == "MorphoSyntaxAnalysis") { var list = new List<string>(); Objsurs(r, list); sense.Msa = list.FirstOrDefault(); }
                        else if (name == "Gloss") Alternatives(r, sense.Gloss);
                        else if (name == "Definition") MultiStringAlternatives(r, sense.Definition);
                        else if (name == "Senses") Objsurs(r, sense.Subsenses);
                        else r.Skip();
                    });
                    senses[guid] = sense;
                    break;
                }
                case "PartOfSpeech":
                {
                    var category = new RawCategory { Parent = reader.GetAttribute("ownerguid") };
                    Children(reader, (name, r) =>
                    {
                        if (name == "Name") Alternatives(r, category.Name);
                        else if (name == "Abbreviation") Alternatives(r, category.Abbreviation);
                        else r.Skip();
                    });
                    categories[guid] = category;
                    break;
                }
                case "MoInflClass":
                {
                    var inflClass = new RawCategory();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Name") Alternatives(r, inflClass.Name);
                        else if (name == "Abbreviation") Alternatives(r, inflClass.Abbreviation);
                        else r.Skip();
                    });
                    inflClasses[guid] = inflClass;
                    break;
                }
                case "LexEntryInflType":
                {
                    var inflType = new RawInflType();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Name") Alternatives(r, inflType.Name);
                        else if (name == "GlossAppend") Alternatives(r, inflType.GlossAppend);
                        else if (name == "InflFeats") inflType.InflFeats = One(r);
                        else r.Skip();
                    });
                    inflTypes[guid] = inflType;
                    break;
                }
                case "FsFeatStruc":
                {
                    var specs = new List<string>();
                    Children(reader, (name, r) =>
                    {
                        if (name == "FeatureSpecs") Objsurs(r, specs);
                        else r.Skip();
                    });
                    if (specs.Count > 0) featStrucs[guid] = specs;
                    break;
                }
                case "FsClosedValue" or "FsComplexValue":
                {
                    var spec = new RawFeatureSpec { Kind = cls };
                    Children(reader, (name, r) =>
                    {
                        if (name == "Feature") spec.Feature = One(r);
                        else if (name == "Value") spec.Value = One(r);
                        else r.Skip();
                    });
                    featureSpecs[guid] = spec;
                    break;
                }
                case "FsClosedFeature" or "FsComplexFeature" or "FsOpenFeature":
                {
                    var names = new List<(string Ws, string Text)>();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Name") Alternatives(r, names);
                        else r.Skip();
                    });
                    featureNames[guid] = names;
                    break;
                }
                case "FsSymFeatVal":
                {
                    var names = new List<(string Ws, string Text)>();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Name") Alternatives(r, names);
                        else r.Skip();
                    });
                    featureValueNames[guid] = names;
                    break;
                }
                case "MoStemMsa" or "MoInflAffMsa" or "MoDerivAffMsa" or "MoUnclassifiedAffixMsa":
                {
                    msaClass[guid] = cls;
                    string? from = null, to = null, fromClass = null, toClass = null;
                    Children(reader, (name, r) =>
                    {
                        if (name == "PartOfSpeech") { from = One(r); if (cls == "MoStemMsa" && from is not null) { stemCategory[guid] = from; nonBareStemMsas.Add(guid); } }
                        else if (name == "FromPartOfSpeech") from = One(r);
                        else if (name == "ToPartOfSpeech") to = One(r);
                        else if (name == "InflectionClass") { fromClass = One(r); if (cls == "MoStemMsa" && fromClass is not null) nonBareStemMsas.Add(guid); }
                        else if (name == "FromInflectionClass") fromClass = One(r);
                        else if (name == "ToInflectionClass") toClass = One(r);
                        else if (name == "MsFeatures" && cls == "MoStemMsa") { if (One(r) is { } fs) stemMsaFeatures[guid] = fs; }
                        else if (name == "ProdRestrict" && cls == "MoStemMsa") { var restrictions = new List<string>(); Objsurs(r, restrictions); if (restrictions.Count > 0) nonBareStemMsas.Add(guid); }
                        else r.Skip();
                    });
                    msaCategory[guid] = cls == "MoDerivAffMsa" ? (from, to) : (from, null);
                    msaClasses[guid] = cls == "MoDerivAffMsa" ? (fromClass, toClass) : (fromClass, null);
                    break;
                }
                case "CmAgent":
                {
                    var agent = new RawAgent();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Human") { agent.Human = string.Equals(r.GetAttribute("val"), "true", StringComparison.OrdinalIgnoreCase); r.Skip(); }
                        else if (name == "Name") Alternatives(r, agent.Name);
                        else if (name == "Approves") agent.Approves = One(r);
                        else if (name == "Disapproves") agent.Disapproves = One(r);
                        else r.Skip();
                    });
                    agents[guid] = agent;
                    break;
                }
                case "WfiWordform":
                {
                    var wordform = new RawWordform();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Form") Alternatives(r, wordform.Forms);
                        else if (name == "Analyses") Objsurs(r, wordform.Analyses);
                        else r.Skip();
                    });
                    if (wordform.Analyses.Count > 0) wordforms.Add(wordform);
                    break;
                }
                case "WfiAnalysis":
                {
                    var analysis = new RawAnalysis();
                    Children(reader, (name, r) =>
                    {
                        if (name == "MorphBundles") Objsurs(r, analysis.Bundles);
                        else if (name == "Evaluations") Objsurs(r, analysis.Evaluations);
                        else r.Skip();
                    });
                    if (analysis.Evaluations.Count > 0 && analysis.Bundles.Count > 0) analyses[guid] = analysis;
                    break;
                }
                case "WfiMorphBundle":
                {
                    string? form = null, msa = null, inflType = null;
                    Children(reader, (name, r) =>
                    {
                        if (name == "Morph") form = One(r);
                        else if (name == "Msa") msa = One(r);
                        else if (name == "InflType") inflType = One(r);
                        else r.Skip();
                    });
                    bundles[guid] = (form, msa, inflType);
                    break;
                }
                case "LangProject":
                    Children(reader, (name, r) =>
                    {
                        if (name == "CurAnalysisWss") Words(r, analysisWss);
                        else if (name == "AnalysisWss") Words(r, allAnalysisWss);
                        else if (name == "CurVernWss") Words(r, vernacularWss);
                        else r.Skip();
                    });
                    break;
                case "MoMorphType":
                {
                    string prefix = "", postfix = "";
                    var typeName = new List<(string Ws, string Text)>();
                    Children(reader, (name, r) =>
                    {
                        if (name == "Prefix") prefix = Unicode(r);
                        else if (name == "Postfix") postfix = Unicode(r);
                        else if (name == "Name") Alternatives(r, typeName);
                        else r.Skip();
                    });
                    affixMarks[guid] = (prefix, postfix);
                    morphTypeNames[guid] = typeName.FirstOrDefault(alternative => alternative.Ws == "en" && alternative.Text.Length > 0).Text;
                    break;
                }
                default:
                    if (cls.StartsWith("Mo", StringComparison.Ordinal) && cls.EndsWith("Msa", StringComparison.Ordinal)) msaClass[guid] = cls;
                    if (cls.StartsWith("Mo", StringComparison.Ordinal) && (cls.EndsWith("Allomorph", StringComparison.Ordinal) || cls == "MoAffixProcess")) allomorphs.Add(guid);
                    if (cls.StartsWith("Mo", StringComparison.Ordinal) && (cls.EndsWith("Allomorph", StringComparison.Ordinal) || cls == "MoAffixProcess"))
                    {
                        var form = new RawForm { IsAffix = cls is "MoAffixAllomorph" or "MoAffixProcess" };
                        Children(reader, (name, r) =>
                        {
                            if (name == "Form") Alternatives(r, form.Form);
                            else if (name == "MorphType") { var list = new List<string>(); Objsurs(r, list); form.MorphType = list.FirstOrDefault(); }
                            else r.Skip();
                        });
                        forms[guid] = form;
                        break;
                    }
                    reader.Skip();
                    break;
            }
        }

        // Each gloss is read in one writing system alone, so none borrows another's.
        var glossWss = analysisWss.Concat(allAnalysisWss.Where(ws => !analysisWss.Contains(ws))).Distinct().ToList();
        if (glossWss.Count == 0) glossWss.Add("en");
        analysisWss.AddRange(allAnalysisWss.Where(ws => !analysisWss.Contains(ws)));
        if (!analysisWss.Contains("en")) analysisWss.Add("en");
        var rows = new List<LexiconAnalysis>();
        var headwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var morphTypes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var own = Numbered(entry.Senses, senses, "").ToList();
            var isStub = IsStubEntry(entry, entryRefs, own, msaClass, nonBareStemMsas, stemMsaFeatures, featStrucs);
            var headword = headwords[entry.Guid] = HeadWordOf(entry, forms, affixMarks, vernacularWss);
            var morphType = morphTypes[entry.Guid] = entry.Lexeme is { } lexemeId && forms.TryGetValue(lexemeId, out var lexemeForm) && lexemeForm.MorphType is { } typeId
                ? morphTypeNames.GetValueOrDefault(typeId) : null;
            foreach (var msa in entry.Msas)
            {
                var usesMsa = own.Where(each => string.Equals(each.Sense.Msa, msa, StringComparison.OrdinalIgnoreCase))
                    .Select(each => new LexiconSense(each.Id, glossWss.Concat(each.Sense.Gloss.Select(alternative => alternative.Ws)).Distinct()
                        .ToDictionary(ws => ws, ws => GlossIn(each.Sense.Gloss, ws)), each.Outline)).ToList();
                var ends = msaCategory.GetValueOrDefault(msa);
                var derivational = msaClass.GetValueOrDefault(msa) == "MoDerivAffMsa";
                rows.Add(new LexiconAnalysis(msa, entry.Guid, MorphCatalog.KindOf(msaClass.GetValueOrDefault(msa) ?? ""), headword, morphType, usesMsa,
                    stemCategory.TryGetValue(msa, out var category) ? ClassesOf(category, categories, analysisWss) : null,
                    derivational ? null : Described((ends.From, null), categories, analysisWss),
                    derivational ? Described((ends.From, null), categories, analysisWss) : null, derivational ? Described((ends.To, null), categories, analysisWss) : null,
                    Described(msaClasses.GetValueOrDefault(msa), inflClasses, analysisWss), isStub));
            }
        }
        var allCategories = categories.Values.Select(category => new LexiconCategory(GlossOf(category.Name, analysisWss), GlossOf(category.Abbreviation, analysisWss))).ToList();
        var resolvedInflTypes = inflTypes.ToDictionary(
            pair => pair.Key,
            pair => new LexiconInflType(
                GlossOf(pair.Value.Name, analysisWss),
                GlossOf(pair.Value.GlossAppend, analysisWss),
                BracketFeatures(pair.Value.InflFeats, featStrucs, featureSpecs, featureNames, featureValueNames, analysisWss)),
            StringComparer.OrdinalIgnoreCase);
        var defaultVernacular = vernacularWss.Count > 0 ? vernacularWss[0] : null;
        var listedForms = forms.ToDictionary(pair => pair.Key, pair => ListedIn(pair.Value.Form, defaultVernacular), StringComparer.OrdinalIgnoreCase);
        var approved = ReadApproved(agents, wordforms, analyses, bundles);
        var wholeEntryForms = ReadWholeEntryForms(entries, forms, vernacularWss);
        var lexicon = new FwdataLexicon
        {
            Analyses = rows, Allomorphs = allomorphs, Categories = allCategories, InflTypes = resolvedInflTypes, AnalysisWritingSystems = glossWss,
            VernacularWritingSystem = defaultVernacular, ListedForms = listedForms, ApprovedAnalyses = approved, WholeEntryForms = wholeEntryForms,
        };
        if (!withForms) return lexicon;
        var allomorphForms = forms.Select(pair => (pair.Key, Text: Best(pair.Value.Form, vernacularWss)))
            .Where(pair => pair.Text is not null).ToDictionary(pair => pair.Key, pair => pair.Text!.Normalize(NormalizationForm.FormD), StringComparer.OrdinalIgnoreCase);
        var known = entries.Select(entry => new LexiconEntry(entry.Guid, headwords[entry.Guid],
            FormsOf(entry, forms), [.. entry.Msas.Select(msa => (msa, msaClass.GetValueOrDefault(msa) ?? ""))],
            [.. Numbered(entry.Senses, senses, "").Select(each => (each.Id, each.Sense.Msa))],
            [.. (entry.Lexeme is null ? [] : new[] { entry.Lexeme }).Concat(entry.Alternates)],
            entry.Senses.Count == 0
                ? [.. entry.EntryRefs.Select(id => entryRefs.GetValueOrDefault(id))
                    .Where(entryRef => entryRef is not null)
                    .SelectMany(entryRef => entryRef!.Components)
                    .Distinct(StringComparer.OrdinalIgnoreCase)]
                : [],
            morphTypes.GetValueOrDefault(entry.Guid))).ToList();
        return new FwdataLexicon
        {
            Analyses = rows, Allomorphs = allomorphs, Categories = allCategories, InflTypes = resolvedInflTypes, Forms = new LexiconForms(known, KnownIds(objectIds!)),
            AllomorphForms = allomorphForms, AnalysisWritingSystems = glossWss, VernacularWritingSystem = defaultVernacular,
            ListedForms = listedForms, ApprovedAnalyses = approved, WholeEntryForms = wholeEntryForms,
        };
    }

    // Matches LexiconSubjectReaders.IsStubEntry so entries and words agree on stub classification.
    private static bool IsStubEntry(
        RawEntry entry,
        Dictionary<string, RawEntryRef> entryRefs,
        List<(string Id, RawSense Sense, string Outline)> ownSenses,
        Dictionary<string, string> msaClass,
        HashSet<string> nonBareStemMsas,
        Dictionary<string, string> stemMsaFeatures,
        Dictionary<string, List<string>> featStrucs)
    {
        foreach (var refId in entry.EntryRefs)
        {
            if (!entryRefs.TryGetValue(refId, out var entryRef)) continue;
            if (entryRef.RefType == SIL.LCModel.LexEntryRefTags.krtVariant) return false;
            if (entryRef.RefType == SIL.LCModel.LexEntryRefTags.krtComplexForm && entryRef.Components.Count > 0) return false;
        }
        foreach (var (_, sense, _) in ownSenses)
            if (HasAnyText(sense.Gloss) || HasAnyText(sense.Definition)) return false;
        foreach (var msa in entry.Msas)
        {
            if (msaClass.GetValueOrDefault(msa) != "MoStemMsa") return false;
            if (nonBareStemMsas.Contains(msa)) return false;
            if (stemMsaFeatures.TryGetValue(msa, out var featStrucId) && featStrucs.ContainsKey(featStrucId)) return false;
        }
        return true;
    }

    private static bool HasAnyText(List<(string Ws, string Text)> alternatives) =>
        alternatives.Any(alternative => !string.IsNullOrWhiteSpace(alternative.Text) && alternative.Text != "***");

    // NFD keys of non-affix entries (abstract ones included), without homograph digits or affix forms.
    private static HashSet<string> ReadWholeEntryForms(List<RawEntry> entries, Dictionary<string, RawForm> forms, List<string> vernacularWss)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var lexeme = entry.Lexeme is { } lexemeId && forms.TryGetValue(lexemeId, out var foundLexeme) ? foundLexeme : null;
            var isWholeEntry = lexeme is null
                ? entry.Alternates.Count == 0 || entry.Alternates.Any(id => !(forms.TryGetValue(id, out var alt) && alt.IsAffix))
                : !lexeme.IsAffix;
            if (!isWholeEntry) continue;
            AddVernacular(entry.Citation);
            if (lexeme is not null) AddVernacular(lexeme.Form);
            foreach (var altId in entry.Alternates)
                if (forms.TryGetValue(altId, out var alt) && !alt.IsAffix)
                    AddVernacular(alt.Form);
        }
        return result;

        void AddVernacular(List<(string Ws, string Text)> alternatives)
        {
            foreach (var (ws, text) in alternatives)
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (vernacularWss.Count > 0 && !vernacularWss.Contains(ws)) continue;
                result.Add(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(text));
            }
        }
    }

    // The bracketed notation LexiconSubjectReaders uses for affix features: [feature:value, feature:[nested]].
    private static string? BracketFeatures(string? featStrucId,
        Dictionary<string, List<string>> featStrucs,
        Dictionary<string, RawFeatureSpec> featureSpecs,
        Dictionary<string, List<(string Ws, string Text)>> featureNames,
        Dictionary<string, List<(string Ws, string Text)>> featureValueNames,
        List<string> analysisWss,
        HashSet<string>? visited = null)
    {
        if (featStrucId is null || !featStrucs.TryGetValue(featStrucId, out var specIds) || specIds.Count == 0)
            return null;
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!visited.Add(featStrucId)) return null;
        var parts = new List<(string Name, string Value)>();
        foreach (var specId in specIds)
        {
            if (!featureSpecs.TryGetValue(specId, out var spec) || spec.Feature is null) continue;
            var name = featureNames.TryGetValue(spec.Feature, out var n) ? GlossOf(n, analysisWss) ?? "" : "";
            var value = spec.Kind switch
            {
                "FsClosedValue" => spec.Value is not null && featureValueNames.TryGetValue(spec.Value, out var v)
                    ? GlossOf(v, analysisWss) ?? "" : "",
                "FsComplexValue" => BracketFeatures(spec.Value, featStrucs, featureSpecs, featureNames,
                    featureValueNames, analysisWss, visited) ?? "[]",
                _ => "",
            };
            parts.Add((name, value));
        }
        if (parts.Count == 0) return null;
        return "[" + string.Join(", ", parts
            .OrderBy(part => part.Name, StringComparer.Ordinal)
            .Select(part => part.Value.Length == 0 ? part.Name : part.Name + ":" + part.Value)) + "]";
    }

    private static string? One(XmlReader reader) { var list = new List<string>(); Objsurs(reader, list); return list.Count > 0 ? list[0] : null; }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ReadApproved(Dictionary<string, RawAgent> agents,
        List<RawWordform> wordforms, Dictionary<string, RawAnalysis> analyses, Dictionary<string, (string? Form, string? Msa, string? InflType)> bundles)
    {
        if (agents.Count == 0 || wordforms.Count == 0 || analyses.Count == 0) return new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var defaultUser = agents.GetValueOrDefault(DefaultUserAgentGuid)
            ?? agents.Values.FirstOrDefault(agent => agent.Human && agent.Name.Any(name => string.Equals(name.Text, "default user", StringComparison.OrdinalIgnoreCase)));
        var evalMap = new Dictionary<string, (bool IsDefaultUser, bool Human, bool Approves)>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in agents.Values)
        {
            var isDefault = ReferenceEquals(agent, defaultUser);
            if (agent.Approves is { } approves) evalMap[approves] = (isDefault, agent.Human, true);
            if (agent.Disapproves is { } disapproves) evalMap[disapproves] = (isDefault, agent.Human, false);
        }
        bool IsHumanApproved(List<string> evaluationIds)
        {
            var otherApproved = false;
            foreach (var id in evaluationIds)
            {
                if (!evalMap.TryGetValue(id, out var evaluation)) continue;
                if (evaluation.IsDefaultUser) return evaluation.Approves;
                if (evaluation.Human && evaluation.Approves) otherApproved = true;
            }
            return otherApproved;
        }
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var wordform in wordforms)
        {
            var keys = new List<string>();
            foreach (var analysisId in wordform.Analyses)
            {
                if (!analyses.TryGetValue(analysisId, out var analysis) || !IsHumanApproved(analysis.Evaluations)) continue;
                var resolved = new (string? Form, string? Msa, string? InflType)[analysis.Bundles.Count];
                var complete = true;
                for (var index = 0; index < analysis.Bundles.Count; index++)
                    if (!bundles.TryGetValue(analysis.Bundles[index], out resolved[index])) { complete = false; break; }
                if (complete) keys.Add(ApprovedAnalysisKey.Of(resolved));
            }
            if (keys.Count == 0) continue;
            foreach (var (_, text) in wordform.Forms)
            {
                if (string.IsNullOrEmpty(text)) continue;
                var nfc = text.Normalize(NormalizationForm.FormC);
                if (!result.TryGetValue(nfc, out var set)) result[nfc] = set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in keys) set.Add(key);
            }
        }
        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)pair.Value, StringComparer.Ordinal);
    }

    // LibLCM hands back text in NFD, and the file holds NFC.
    private static string? GlossOf(List<(string Ws, string Text)> alternatives, List<string> analysisWss)
    {
        string? text = null;
        foreach (var ws in analysisWss)
        {
            var found = alternatives.FirstOrDefault(alternative => alternative.Ws == ws && alternative.Text.Length > 0);
            if (found.Text is not null) { text = found.Text; break; }
        }
        return string.IsNullOrWhiteSpace(text) || text == "***" ? null : text.Normalize(NormalizationForm.FormD);
    }

    // The form in the default vernacular writing system only, as written; blank is none.
    private static string? ListedIn(List<(string Ws, string Text)> alternatives, string? ws)
    {
        var found = ws is null ? default : alternatives.FirstOrDefault(alternative => alternative.Ws == ws);
        return string.IsNullOrWhiteSpace(found.Text) ? null : found.Text;
    }

    // The gloss in one writing system only; blank and *** are none, and no other writing system stands in.
    private static string? GlossIn(List<(string Ws, string Text)> alternatives, string ws)
    {
        var found = alternatives.FirstOrDefault(alternative => alternative.Ws == ws && alternative.Text.Length > 0);
        return string.IsNullOrWhiteSpace(found.Text) || found.Text == "***" ? null : found.Text.Normalize(NormalizationForm.FormD);
    }

    // A category's names and abbreviations, then those of each owner above it.
    private static IReadOnlyList<string>? ClassesOf(string guid, Dictionary<string, RawCategory> categories, List<string> analysisWss)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var at = guid; at is not null && seen.Add(at) && categories.TryGetValue(at, out var category); at = category.Parent)
        {
            if (GlossOf(category.Name, analysisWss) is { } name) names.Add(name);
            if (GlossOf(category.Abbreviation, analysisWss) is { } abbreviation) names.Add(abbreviation);
        }
        return names.Count == 0 ? null : names;
    }

    // A category or class by name, else abbreviation; a derivational analysis names both ends as From>To.
    private static string? Described((string? From, string? To) ends, Dictionary<string, RawCategory> known, List<string> analysisWss)
    {
        string? Name(string? id) => id is not null && known.TryGetValue(id, out var found) ? GlossOf(found.Name, analysisWss) ?? GlossOf(found.Abbreviation, analysisWss) : null;
        var (from, to) = (Name(ends.From), Name(ends.To));
        return to is null ? from : $"{from ?? "?"}>{to}";
    }

    private static string? Best(List<(string Ws, string Text)> alternatives, List<string> order)
    {
        foreach (var ws in order)
        {
            var found = alternatives.FirstOrDefault(alternative => alternative.Ws == ws && alternative.Text.Length > 0);
            if (found.Text is not null) return found.Text;
        }
        return null;
    }

    // Default vernacular: citation, lexeme, first alternate only, else ???; markers on all but a citation.
    private static string HeadWordOf(RawEntry entry, Dictionary<string, RawForm> forms, Dictionary<string, (string Prefix, string Postfix)> marks, List<string> vernacular)
    {
        string[] defaultWs = vernacular.Count > 0 ? [vernacular[0]] : [];
        var text = Best(entry.Citation, defaultWs.ToList());
        if (text is null)
        {
            RawForm? lexeme = entry.Lexeme is { } id && forms.TryGetValue(id, out var found) ? found : null;
            text = (lexeme is null ? null : Best(lexeme.Form, defaultWs.ToList()))
                ?? entry.Alternates.Take(1).Select(alternate => forms.TryGetValue(alternate, out var form) ? Best(form.Form, defaultWs.ToList()) : null).FirstOrDefault(value => value is not null)
                ?? "???";
            var (prefix, postfix) = lexeme?.MorphType is { } type && marks.TryGetValue(type, out var mark) ? mark : ("", "");
            text = prefix + text + postfix;
        }
        if (entry.Homograph > 0) text += entry.Homograph.ToString(CultureInfo.InvariantCulture);
        return text.Normalize(NormalizationForm.FormD);
    }

    private static Func<string, bool> KnownIds(List<Guid> ids)
    {
        var sorted = ids.ToArray();
        Array.Sort(sorted);
        return text => Guid.TryParse(text, out var id) && Array.BinarySearch(sorted, id) >= 0;
    }

    private static List<string> FormsOf(RawEntry entry, Dictionary<string, RawForm> forms)
    {
        var result = new List<string>();
        foreach (var id in (entry.Lexeme is null ? [] : new[] { entry.Lexeme }).Concat(entry.Alternates))
            if (forms.TryGetValue(id, out var form))
                result.AddRange(form.Form.Where(alternative => alternative.Text.Length > 0).Select(alternative => alternative.Text));
        return result;
    }

    private static void Children(XmlReader reader, Action<string, XmlReader> each)
    {
        if (reader.IsEmptyElement) { reader.Read(); return; }
        reader.Read();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType == XmlNodeType.Element) each(reader.Name, reader); else reader.Read();
        }
        reader.Read();
    }

    private static void Objsurs(XmlReader reader, List<string> into) =>
        Children(reader, (name, r) => { if (name == "objsur") into.Add(r.GetAttribute("guid") ?? ""); r.Skip(); });

    private static void Alternatives(XmlReader reader, List<(string, string)> into) =>
        Children(reader, (name, r) =>
        {
            if (name is "AUni") { var ws = r.GetAttribute("ws") ?? ""; into.Add((ws, r.ReadElementContentAsString())); }
            else r.Skip();
        });

    private static void MultiStringAlternatives(XmlReader reader, List<(string, string)> into) =>
        Children(reader, (name, r) =>
        {
            if (name != "AStr") { r.Skip(); return; }
            var ws = r.GetAttribute("ws") ?? "";
            var text = new StringBuilder();
            Children(r, (child, run) =>
            {
                if (child == "Run") text.Append(run.ReadElementContentAsString());
                else run.Skip();
            });
            into.Add((ws, text.ToString()));
        });

    private static void Words(XmlReader reader, List<string> into) =>
        Children(reader, (_, r) => into.AddRange(r.ReadElementContentAsString().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));

    private static string Unicode(XmlReader reader)
    {
        var text = "";
        Children(reader, (name, r) => { if (name == "Uni") text = r.ReadElementContentAsString(); else r.Skip(); });
        return text;
    }
}

/// <summary>The project's model version is not the one the streaming reader reads.</summary>
internal sealed class UnsupportedModelVersionException(string? version) : Exception(Describe(version))
{
    private static string Describe(string? version) =>
        int.TryParse(version, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > int.Parse(FwdataLexicon.SupportedVersion, CultureInfo.InvariantCulture)
            ? $"its model version is {version}, newer than the {FwdataLexicon.SupportedVersion} this Motif reads; use a Motif that is as new as the project"
            : $"its model version is {version ?? "unknown"}, not {FwdataLexicon.SupportedVersion}; open it in FieldWorks once to upgrade it";
}

/// <summary>One entry as a person names it: the headword shown for it and every form it is written with.</summary>
/// <param name="Guid">The entry's id.</param>
/// <param name="HeadWord">The headword shown for the entry.</param>
/// <param name="Forms">Every form the entry is written with.</param>
/// <param name="Msas">Each analysis id with its LibLCM class.</param>
/// <param name="Senses">Each sense id with the analysis it names, when it names one; empty when the reader did not collect them.</param>
/// <param name="AllomorphIds">The ids of the entry's lexeme form and alternate forms; empty when the reader did not collect them.</param>
/// <param name="VariantTargets">The main entries or senses named by the entry's variant references; null or empty when it is not a variant.</param>
/// <param name="MorphType">The English name of the entry's lexeme form morph type (for example <c>circumfix</c>), when known.</param>
internal sealed record LexiconEntry(string Guid, string HeadWord, IReadOnlyList<string> Forms, IReadOnlyList<(string Msa, string Class)> Msas,
    IReadOnlyList<(string Sense, string? Msa)>? Senses = null, IReadOnlyList<string>? AllomorphIds = null,
    IReadOnlyList<string>? VariantTargets = null, string? MorphType = null);

/// <summary>
/// Names a morpheme of the project by what a person types, as <see cref="FormsMorphemeResolver"/> does through LibLCM:
/// <c>entry:msa</c>, an entry or analysis guid, or a form of the lexicon. It never guesses between two.
/// </summary>
internal sealed class LexiconForms
{
    private readonly Dictionary<string, LexiconEntry> _entries;
    private readonly Dictionary<string, (LexiconEntry Owner, string Class)> _msas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (LexiconEntry Owner, string Msa)> _senseTargets = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<string, bool> _exists;

    public LexiconForms(IReadOnlyList<LexiconEntry> entries, Func<string, bool> exists)
    {
        _exists = exists;
        _entries = entries.ToDictionary(entry => entry.Guid, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            foreach (var (msa, cls) in entry.Msas) _msas[msa] = (entry, cls);
            if (entry.Senses is not null)
                foreach (var (sense, msa) in entry.Senses)
                    if (msa is not null) _senseTargets[sense] = (entry, msa);
        }
    }

    /// <summary>The entries, for a test that compares them with LibLCM's.</summary>
    internal IEnumerable<LexiconEntry> Entries => _entries.Values;

    /// <summary>The entry with this id, or null.</summary>
    internal LexiconEntry? Entry(string guid) => _entries.GetValueOrDefault(guid);

    /// <summary>The entry that owns the analysis with this id, or null.</summary>
    internal LexiconEntry? OwnerOfMsa(string msa) => _msas.TryGetValue(msa, out var owned) ? owned.Owner : null;

    /// <summary>The owning entry and analysis of the sense with this id, or null.</summary>
    internal (LexiconEntry Owner, string Msa)? SenseTarget(string sense) =>
        _senseTargets.TryGetValue(sense, out var target) ? target : null;

    /// <summary>Names the morpheme <paramref name="spec"/>; a root must be a stem, any other morpheme an affix.</summary>
    public MorphemeLookup Resolve(string spec, bool asRoot)
    {
        if (FormsMorphemeResolver.TryPair(spec, out var entryText, out var msaText))
        {
            if (!_msas.TryGetValue(msaText, out var owned) || !string.Equals(owned.Owner.Guid, entryText, StringComparison.Ordinal))
                return FormsMorphemeResolver.Unresolved(spec, $"'{spec}' is not an analysis of that entry in the project.");
            return Found(owned.Owner, msaText, owned.Class, asRoot, spec);
        }
        if (FormsMorphemeResolver.TryGuid(spec, out var guid))
        {
            if (_msas.TryGetValue(guid, out var single)) return Found(single.Owner, guid, single.Class, asRoot, spec);
            if (_entries.TryGetValue(guid, out var entry)) return OfEntry(entry, asRoot, spec);
            return FormsMorphemeResolver.Unresolved(spec, _exists(guid)
                ? $"The id '{spec}' names neither an entry nor an analysis."
                : $"No entry or analysis has the id '{spec}' in the project.");
        }
        return ByForm(spec, asRoot);
    }

    /// <summary>The entry that <paramref name="spec"/> names; throws the refusal when it names none.</summary>
    public string EntryOf(string spec, bool asRoot)
    {
        var lookup = Resolve(spec, asRoot);
        return (lookup.Morpheme ?? throw new QueryRefusalException(lookup.Refusal!)).EntryGuid;
    }

    private MorphemeLookup ByForm(string text, bool asRoot)
    {
        var wanted = FormsMorphemeResolver.Bare(text);
        var matches = _entries.Values
            .Where(entry => FormsOf(entry).Any(form => string.Equals(FormsMorphemeResolver.Bare(form), wanted, StringComparison.Ordinal)))
            .OrderBy(entry => Guid.Parse(entry.Guid))
            .ToArray();
        if (matches.Length == 0)
            return FormsMorphemeResolver.Unresolved(text, $"No entry in the project has the form '{text}'.");
        var usable = matches.Where(entry => Candidates(entry, asRoot).Any()).ToArray();
        if (usable.Length == 0)
            return FormsMorphemeResolver.Unresolved(text, $"'{text}' names {matches.Length.ToString(CultureInfo.InvariantCulture)} " +
                $"entr{(matches.Length == 1 ? "y" : "ies")}, but none has {(asRoot ? "a stem" : "an affix")} analysis.");
        if (usable.Length > 1)
            return FormsMorphemeResolver.Ambiguous(text, usable.Select(entry => Describe(entry, asRoot)).ToArray(), usable.Length);
        return OfEntry(usable[0], asRoot, text);
    }

    private static IEnumerable<string> FormsOf(LexiconEntry entry) => entry.HeadWord.Length > 0 ? entry.Forms.Prepend(entry.HeadWord) : entry.Forms;

    private MorphemeLookup OfEntry(LexiconEntry entry, bool asRoot, string spec)
    {
        var candidates = Candidates(entry, asRoot).ToArray();
        if (candidates.Length == 0)
            return FormsMorphemeResolver.Unresolved(spec, $"The entry '{entry.HeadWord}' has no {(asRoot ? "stem" : "affix")} analysis.");
        if (candidates.Length > 1)
            return FormsMorphemeResolver.Ambiguous(spec, candidates.Select(msa => $"{entry.Guid}:{msa.Msa} ({msa.Class})").ToArray(), candidates.Length);
        return Found(entry, candidates[0].Msa, candidates[0].Class, asRoot, spec);
    }

    private static MorphemeLookup Found(LexiconEntry entry, string msa, string className, bool asRoot, string spec)
    {
        if (asRoot && className != ResolvedMorpheme.StemClass)
            return FormsMorphemeResolver.Unresolved(spec, $"The root must be a stem; '{entry.HeadWord}' is {className}.");
        return new MorphemeLookup(new ResolvedMorpheme(entry.Guid, msa, className, entry.HeadWord), null);
    }

    private static IEnumerable<(string Msa, string Class)> Candidates(LexiconEntry entry, bool asRoot) =>
        entry.Msas.Where(msa => (msa.Class == ResolvedMorpheme.StemClass) == asRoot).OrderBy(msa => Guid.Parse(msa.Msa));

    private static string Describe(LexiconEntry entry, bool asRoot) =>
        $"{entry.HeadWord} {entry.Guid} ({string.Join(", ", Candidates(entry, asRoot).Select(msa => msa.Class))})";
}
