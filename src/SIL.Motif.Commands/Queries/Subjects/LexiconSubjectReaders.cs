using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Reads the entries, analyses and senses of an open project copy as subject rows; it never writes.</summary>
public sealed class LexiconSubjectReaders(LcmCache cache, AllomorphAttestation? attested = null)
{
    private readonly LexiconFilter _uses = new();
    private readonly Dictionary<Guid, string?> _names = [];
    private RedundantStemIndex? _redundancy;
    private readonly Dictionary<string, (IReadOnlyDictionary<char, string[]> Index, SegmentClasses Classes)> _segments = [];

    /// <summary>The custom field columns the request names.</summary>
    internal IReadOnlyList<CustomColumn> Custom { get; init; } = [];

    private void AddCustom(ICmObject owner, IReadOnlySet<string> needed, Dictionary<string, JsonNode?> values)
    {
        foreach (var column in Custom)
            if (needed.Contains(column.Column)) values[column.Column] = CustomFieldColumns.Read(cache, owner.Hvo, column);
    }

    /// <summary>The writing systems whose lexeme forms were read as single code points because the project has no grapheme codes in them.</summary>
    public SortedSet<string> CodePointSystems { get; } = new(StringComparer.Ordinal);

    private (IReadOnlyDictionary<char, string[]> Index, SegmentClasses Classes) Segments(string? ws)
    {
        var key = ws ?? cache.ServiceLocator.WritingSystemManager.GetStrFromWs(cache.DefaultVernWs);
        if (_segments.TryGetValue(key, out var cached)) return cached;
        var graphemes = FormSegmentation.Graphemes(cache, key);
        if (graphemes.Count == 0) CodePointSystems.Add(key);
        return _segments[key] = (FormShape.Index(graphemes), FormSegmentation.Classes(cache, key));
    }

    /// <summary>One row per lexical entry carrying the columns in <paramref name="needed"/>.</summary>
    public IEnumerable<SubjectRow> Entries(IReadOnlySet<string> needed)
    {
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().OrderBy(entry => entry.Guid))
            yield return EntryRow(entry, needed);
    }

    private SubjectRow EntryRow(ILexEntry entry, IReadOnlySet<string> needed)
    {
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var id = Id(entry);
        var senses = entry.AllSenses.ToList();
        var forms = Forms(entry);
        values["id"] = id;
        if (needed.Contains("headword")) values["headword"] = entry.HeadWord?.Text;
        if (needed.Contains("lexeme-form")) values["lexeme-form"] = entry.LexemeFormOA is { } lexemeForm ? LexiconReader.FormText(cache, lexemeForm) : null;
        if (needed.Contains("citation-form")) values["citation-form"] = WritingSystemTextReader.First(cache, entry.CitationForm).Text is { Length: > 0 } citation ? citation : null;
        if (needed.Contains("bibliography")) values["bibliography"] = Best(entry.Bibliography);
        if (needed.Contains("created")) values["created"] = QueryTimestamp.Format(entry.DateCreated);
        if (needed.Contains("modified")) values["modified"] = QueryTimestamp.Format(entry.DateModified);
        if (needed.Contains("shape") || needed.Contains("syllables"))
        {
            var lexeme = entry.LexemeFormOA is { } form ? WritingSystemTextReader.First(cache, form.Form) : null;
            var text = lexeme?.Text;
            var segments = string.IsNullOrEmpty(text) ? null : ((IReadOnlyDictionary<char, string[]> Index, SegmentClasses Classes)?)Segments(lexeme!.WritingSystem);
            if (needed.Contains("shape")) values["shape"] = segments is null ? null : FormShape.Get(text!, segments.Value.Index, "shape", segments.Value.Classes);
            if (needed.Contains("syllables")) values["syllables"] = segments is null ? null : long.Parse(FormShape.Get(text!, segments.Value.Index, "syllables", segments.Value.Classes), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (needed.Contains("morph-type")) values["morph-type"] = entry.LexemeFormOA?.MorphTypeRA is { } type ? Name(type) : null;
        if (needed.Contains("category"))
        {
            var categories = LexiconFilter.MsaCategories(entry).DistinctBy(category => category.Guid).Select(category => Name(category)).OfType<string>().ToList();
            values["category"] = Joined(categories);
            flats["category"] = categories;
        }
        if (needed.Contains("class"))
        {
            var classes = LexiconFilter.InflectionClasses(entry).DistinctBy(cls => cls.Guid).ToList();
            values["class"] = Joined(classes.Select(cls => Name(cls)).OfType<string>().ToList());
            flats["class"] = [.. classes.SelectMany(ClassAliases).Distinct(StringComparer.Ordinal)];
        }
        if (needed.Contains("gloss") || needed.Contains("has-gloss") || needed.Contains("glosses"))
        {
            var glosses = senses.Select(sense => Gloss(sense)).Where(gloss => gloss.Length > 0).ToList();
            values["gloss"] = senses.Count > 0 && Gloss(senses[0]) is { Length: > 0 } first ? first : null;
            values["has-gloss"] = glosses.Count > 0;
            values["glosses"] = new JsonArray([.. glosses.Select(gloss => (JsonNode)gloss)]);
        }
        if (needed.Contains("used-by") || needed.Contains("slot") || needed.Contains("template"))
        {
            var uses = _uses.UsesOf(cache, entry, name => LexiconReader.Text(cache, name));
            values["slot"] = uses["slots"]!.DeepClone();
            values["template"] = uses["templates"]!.DeepClone();
            values["used-by"] = uses["slots"]!.AsArray().Count + uses["templates"]!.AsArray().Count;
        }
        if (needed.Contains("search"))
            values["search"] = Search([entry.HeadWord?.Text, .. senses.Select(sense => Gloss(sense)), .. entry.AlternateFormsOS.Select(form => LexiconReader.FormText(cache, form))]);
        if (needed.Contains("form")) values["form"] = new JsonArray([.. FormTexts(entry).Select(text => (JsonNode)text)]);
        foreach (var name in needed)
        {
            if (SubjectDescriptor.WritingSystemOf(name) is not { } ws) continue;
            if (name.StartsWith("lexeme-form@", StringComparison.Ordinal))
            {
                values[name] = entry.LexemeFormOA is { } lexemeIn ? FormIn(lexemeIn, ws) : null;
                continue;
            }
            if (name.StartsWith("pronunciation@", StringComparison.Ordinal))
            {
                values[name] = new JsonArray([.. entry.PronunciationsOS.Select(pronunciation => FormTextIn(pronunciation.Form, ws)).OfType<string>().Select(text => (JsonNode)text)]);
                continue;
            }
            if (name.StartsWith("citation-form@", StringComparison.Ordinal))
            {
                values[name] = FormTextIn(entry.CitationForm, ws);
                continue;
            }
            values[name] = name.StartsWith("forms@", StringComparison.Ordinal)
                ? new JsonArray([.. forms.Select(form => (JsonNode)FormJson(entry, form, needed.Contains("guid"), ws))])
                : new JsonArray([.. forms.Select(form => FormIn(form, ws)).OfType<string>().Select(text => (JsonNode)text)]);
        }
        if (needed.Contains("environment"))
            values["environment"] = new JsonArray([.. AllForms(entry).SelectMany(LexiconFilter.EnvironmentsOf)
                .Select(env => env.StringRepresentation?.Text).OfType<string>().Distinct(StringComparer.Ordinal).Select(text => (JsonNode)text)]);
        if (needed.Contains("stem-name"))
            values["stem-name"] = new JsonArray([.. AllForms(entry).OfType<IMoStemAllomorph>().Select(form => form.StemNameRA)
                .OfType<IMoStemName>().Select(name => LexiconReader.Text(cache, name.Name)).OfType<string>().Distinct(StringComparer.Ordinal).Select(text => (JsonNode)text)]);
        if (needed.Contains("affix")) values["affix"] = entry.LexemeFormOA is IMoAffixForm;
        if (needed.Contains("component") || needed.Contains("complex-form-type")) AddComplexForm(entry, needed, values, flats);
        if (needed.Contains("abstract")) values["abstract"] = entry.LexemeFormOA?.IsAbstract == true;
        if (needed.Contains("stub")) values["stub"] = IsStubEntry(entry);
        if (RedundancyColumns.Any(needed.Contains)) AddRedundancy(entry, needed, values, flats);
        var guids = needed.Contains("guid");
        if (needed.Contains("senses")) values["senses"] = new JsonArray([.. senses.Select(sense => (JsonNode)SenseJson(sense, includeEntry: false, guids))]);
        if (needed.Contains("forms")) values["forms"] = new JsonArray([.. forms.Select(form => (JsonNode)FormJson(entry, form, guids))]);
        if (needed.Contains("msas")) values["msas"] = new JsonArray([.. entry.MorphoSyntaxAnalysesOC.OrderBy(msa => msa.Guid).Select(msa => (JsonNode)MsaJson(msa, includeEntry: false, guids))]);
        if (needed.Contains("environments"))
            values["environments"] = new JsonArray([.. AllForms(entry).SelectMany(Environments).DistinctBy(env => env.Guid)
                .Select(env => (JsonNode)new JsonObject { ["id"] = Id(env), ["name"] = env.StringRepresentation?.Text })]);
        if (needed.Contains("guid")) values["guid"] = entry.Guid.ToString();
        AddCustom(entry, needed, values);
        return new SubjectRow(id, values, flats);
    }

    // Variant references are EntryRefs too; only complex-form ones say what an entry is built from.
    private void AddComplexForm(ILexEntry entry, IReadOnlySet<string> needed, Dictionary<string, JsonNode?> values, Dictionary<string, IReadOnlyList<string>> flats)
    {
        var references = entry.EntryRefsOS.Where(reference => reference.RefType == LexEntryRefTags.krtComplexForm).ToList();
        if (needed.Contains("component"))
        {
            var components = references.SelectMany(reference => reference.ComponentLexemesRS).ToList();
            values["component"] = new JsonArray([.. components.Select(component => (JsonNode)Id(component))]);
            flats["component"] = [.. components.SelectMany(component => component is ILexSense sense ? new[] { Id(sense), Id(sense.Entry) } : [Id(component)])];
        }
        if (needed.Contains("complex-form-type"))
            values["complex-form-type"] = new JsonArray([.. references.SelectMany(reference => reference.ComplexEntryTypesRS)
                .Select(type => Name(type)).OfType<string>().Distinct(StringComparer.Ordinal).Select(name => (JsonNode)name)]);
    }

    private static readonly string[] RedundancyColumns = ["redundant", "redundant-of", "redundancy", "bases"];

    // One lazy index over the whole lexicon serves every row of the run.
    private void AddRedundancy(ILexEntry entry, IReadOnlySet<string> needed, Dictionary<string, JsonNode?> values, Dictionary<string, IReadOnlyList<string>> flats)
    {
        _redundancy ??= new RedundantStemIndex(cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().OrderBy(item => item.Guid),
            form => LexiconReader.FormText(cache, form), item => item.AllSenses.FirstOrDefault() is { } sense ? Gloss(sense) : "");
        var candidates = _redundancy.For(entry);
        var ids = candidates.Select(candidate => Id(candidate.Base)).Distinct(StringComparer.Ordinal).ToList();
        if (needed.Contains("redundant")) values["redundant"] = candidates.Count > 0;
        if (needed.Contains("redundant-of")) values["redundant-of"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        if (needed.Contains("redundancy")) values["redundancy"] = candidates.Count > 0 ? candidates[0].Grade : null;
        if (needed.Contains("bases"))
            values["bases"] = new JsonArray([.. candidates.Select(candidate => (JsonNode)new JsonObject
            {
                ["base"] = Id(candidate.Base),
                ["baseForm"] = candidate.BaseForm,
                ["affix"] = Id(candidate.Affix),
                ["affixForm"] = candidate.AffixForm,
                ["direction"] = candidate.Direction,
                ["categoryCheck"] = candidate.CategoryCheck,
                ["glossMatch"] = candidate.GlossMatch,
            })]);
    }

    /// <summary>One row per analysis carrying the columns in <paramref name="needed"/>.</summary>
    public IEnumerable<SubjectRow> Msas(IReadOnlySet<string> needed)
    {
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().OrderBy(entry => entry.Guid))
            foreach (var msa in entry.MorphoSyntaxAnalysesOC.OrderBy(msa => msa.Guid))
            {
                var json = MsaJson(msa, includeEntry: true, guid: false);
                var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var column in ReadSubjects.Msas.Columns)
                    if (needed.Contains(column.Name) && json.TryGetPropertyValue(column.Key, out var value)) values[column.Name] = value?.DeepClone();
                values["id"] = Id(msa);
                if (needed.Contains("headword")) values["headword"] = entry.HeadWord?.Text;
                if (needed.Contains("to-category") || needed.Contains("to-class"))
                {
                    var derivation = msa as IMoDerivAffMsa;
                    values["to-category"] = derivation?.ToPartOfSpeechRA is { } toCategory ? Name(toCategory) : null;
                    values["to-class"] = derivation?.ToInflectionClassRA is { } toClass ? Name(toClass) : null;
                }
                if (needed.Contains("features-id")) values["features-id"] = FeatureStructureOf(msa) is { } own ? Id(own) : null;
                if (needed.Contains("to-features-id")) values["to-features-id"] = (msa as IMoDerivAffMsa)?.ToMsFeaturesOA is { } toId ? Id(toId) : null;
                if (needed.Contains("to-features")) values["to-features"] = (msa as IMoDerivAffMsa)?.ToMsFeaturesOA is { } toFeatures ? Bracket(toFeatures) : null;
                if (needed.Contains("guid")) values["guid"] = msa.Guid.ToString();
                yield return new SubjectRow(Id(msa), values);
            }
    }

    /// <summary>One row per sense carrying the columns in <paramref name="needed"/>.</summary>
    public IEnumerable<SubjectRow> Senses(IReadOnlySet<string> needed)
    {
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().OrderBy(entry => entry.Guid))
            foreach (var sense in entry.AllSenses)
            {
                var json = SenseJson(sense, includeEntry: true, guid: false);
                var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var column in ReadSubjects.Senses.Columns)
                    if (needed.Contains(column.Name) && json.TryGetPropertyValue(column.Key, out var value)) values[column.Name] = value?.DeepClone();
                values["id"] = Id(sense);
                if (needed.Contains("headword")) values["headword"] = entry.HeadWord?.Text;
                if (needed.Contains("search")) values["search"] = Search([entry.HeadWord?.Text, Gloss(sense)]);
                if (needed.Contains("definition")) values["definition"] = Best(sense.Definition);
                if (needed.Contains("bibliography")) values["bibliography"] = Best(sense.Bibliography);
                if (needed.Contains("source")) values["source"] = sense.Source?.Text is { Length: > 0 } source ? source : null;
                if (needed.Contains("category"))
                    values["category"] = sense.MorphoSyntaxAnalysisRA is { } msa && Categories(msa).FirstOrDefault() is { } category ? Name(category) : null;
                if (needed.Contains("guid")) values["guid"] = sense.Guid.ToString();
                AddCustom(sense, needed, values);
                yield return new SubjectRow(Id(sense), values);
            }
    }

    private JsonObject SenseJson(ILexSense sense, bool includeEntry, bool guid)
    {
        var json = new JsonObject { ["id"] = Id(sense) };
        if (includeEntry) json["entry"] = Id(sense.Entry);
        json["msa"] = sense.MorphoSyntaxAnalysisRA is { } msa ? Id(msa) : null;
        json["gloss"] = Gloss(sense) is { Length: > 0 } gloss ? gloss : null;
        json["outline"] = sense.LexSenseOutline?.Text;
        if (guid) json["guid"] = sense.Guid.ToString();
        return json;
    }

    private JsonObject MsaJson(IMoMorphSynAnalysis msa, bool includeEntry, bool guid)
    {
        var json = new JsonObject { ["id"] = Id(msa) };
        if (includeEntry) json["entry"] = Id(msa.Owner);
        string? kind = msa.ClassName;
        IMoInflClass? cls = null;
        var slots = new List<IMoInflAffixSlot>();
        IFsFeatStruc? features = null;
        IEnumerable<ICmPossibility> exceptions = [];
        switch (msa)
        {
            case IMoStemMsa stem:
                (kind, cls, features, exceptions) = ("stem", stem.InflectionClassRA, stem.MsFeaturesOA, stem.ProdRestrictRC);
                break;
            case IMoInflAffMsa inflectional:
                (kind, features, exceptions) = ("inflectional", inflectional.InflFeatsOA, inflectional.FromProdRestrictRC);
                slots = [.. inflectional.SlotsRC];
                break;
            case IMoDerivAffMsa derivational:
                (kind, cls, features, exceptions) = ("derivational", derivational.FromInflectionClassRA, derivational.FromMsFeaturesOA, derivational.FromProdRestrictRC);
                break;
            case IMoDerivStepMsa step:
                features = step.MsFeaturesOA;
                break;
        }
        json["kind"] = kind;
        json["category"] = Categories(msa).FirstOrDefault() is { } first ? Name(first) : null;
        json["class"] = cls is null ? null : Name(cls);
        json["slots"] = new JsonArray([.. slots.Select(slot => (JsonNode)new JsonObject { ["id"] = Id(slot), ["name"] = LexiconReader.Text(cache, slot.Name) })]);
        json["features"] = features is null ? null : Bracket(features);
        json["exceptionFeatures"] = exceptions.Any() ? "[" + string.Join(", ", exceptions.Select(feature => LexiconReader.Text(cache, feature.Name))) + "]" : null;
        if (msa is IMoDerivAffMsa derivation)
        {
            if (derivation.ToPartOfSpeechRA is { } toCategory) json["toCategory"] = Name(toCategory);
            if (derivation.ToInflectionClassRA is { } toClass) json["toClass"] = Name(toClass);
            if (derivation.ToMsFeaturesOA is { } toFeatures && Bracket(toFeatures) is { } toBracket) json["toFeatures"] = toBracket;
        }
        if (guid) json["guid"] = msa.Guid.ToString();
        return json;
    }

    // The structure the features column shows.
    private static IFsFeatStruc? FeatureStructureOf(IMoMorphSynAnalysis msa) => msa switch
    {
        IMoStemMsa stem => stem.MsFeaturesOA,
        IMoInflAffMsa inflectional => inflectional.InflFeatsOA,
        IMoDerivAffMsa derivational => derivational.FromMsFeaturesOA,
        IMoDerivStepMsa step => step.MsFeaturesOA,
        _ => null,
    };

    private static IEnumerable<IPartOfSpeech> Categories(IMoMorphSynAnalysis msa) => (msa switch
    {
        IMoStemMsa stem => new[] { stem.PartOfSpeechRA },
        IMoInflAffMsa inflectional => [inflectional.PartOfSpeechRA],
        IMoDerivAffMsa derivational => [derivational.FromPartOfSpeechRA],
        IMoDerivStepMsa step => [step.PartOfSpeechRA],
        IMoUnclassifiedAffixMsa unclassified => [unclassified.PartOfSpeechRA],
        _ => Array.Empty<IPartOfSpeech>(),
    }).OfType<IPartOfSpeech>();

    // The bracketed notation FieldWorks shows a feature structure in: [feature:value, feature:[nested]].
    private string? Bracket(IFsFeatStruc structure)
    {
        var parts = structure.FeatureSpecsOC.Where(spec => spec.FeatureRA is not null).Select(spec => (Name: LexiconReader.Text(cache, spec.FeatureRA!.Name) ?? "", Value: spec switch
        {
            IFsClosedValue { ValueRA: { } value } => LexiconReader.Text(cache, value.Name) ?? "",
            IFsComplexValue { ValueOA: IFsFeatStruc nested } => Bracket(nested) ?? "[]",
            _ => "",
        })).OrderBy(part => part.Name, StringComparer.Ordinal).Select(part => part.Value.Length == 0 ? part.Name : part.Name + ":" + part.Value).ToList();
        return parts.Count == 0 ? null : "[" + string.Join(", ", parts) + "]";
    }

    // The form as stored in one named writing system, or null; never the best of several.
    private string? FormIn(IMoForm form, string ws) =>
        form.Form.get_String(cache.ServiceLocator.WritingSystemManager.GetWsFromStr(ws)).Text is { Length: > 0 } text && text != "***" ? text : null;

    private string? FormTextIn(IMultiUnicode text, string ws) =>
        text.get_String(cache.ServiceLocator.WritingSystemManager.GetWsFromStr(ws)).Text is { Length: > 0 } value && value != "***" ? value : null;

    private JsonObject FormJson(ILexEntry entry, IMoForm form, bool guid, string? ws = null)
    {
        var isLexeme = form.Guid == entry.LexemeFormOA?.Guid;
        var variant = isLexeme && entry.EntryRefsOS.Any(reference => reference.RefType == LexEntryRefTags.krtVariant);
        var json = new JsonObject
        {
            ["id"] = Id(form),
            ["form"] = ws is null ? LexiconReader.FormText(cache, form) : FormIn(form, ws),
            ["kind"] = variant ? "variant" : isLexeme ? "lexeme" : "alternate",
            ["morphType"] = form.MorphTypeRA is { } type ? Name(type) : null,
            ["environments"] = new JsonArray([.. Environments(form).Select(env => (JsonNode)new JsonObject { ["id"] = Id(env), ["name"] = env.StringRepresentation?.Text })]),
            ["classes"] = new JsonArray([.. (form is IMoAffixForm affix
                ? affix.InflectionClassesRC.Select(cls => (Id: Id(cls), Name: LexiconReader.Text(cache, cls.Name)))
                    .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id, StringComparer.Ordinal)
                    .Select(item => (JsonNode)new JsonObject { ["id"] = item.Id, ["name"] = item.Name })
                : [])]),
            ["stemName"] = form is IMoStemAllomorph { StemNameRA: { } stemName } ? LexiconReader.Text(cache, stemName.Name) : null,
        };
        if (attested is { Partial: null }) json["attested"] = attested.Of(Id(form)).ToJson();
        if (guid) json["guid"] = form.Guid.ToString();
        return json;
    }

    private static IEnumerable<IPhEnvironment> Environments(IMoForm form) => form switch
    {
        IMoStemAllomorph stem => stem.PhoneEnvRC,
        IMoAffixAllomorph affix => affix.PhoneEnvRC.Concat(affix.PositionRS),
        _ => [],
    };

    private static bool IsStubEntry(ILexEntry entry)
    {
        foreach (var reference in entry.EntryRefsOS)
        {
            if (reference.RefType == LexEntryRefTags.krtVariant) return false;
            if (reference.RefType == LexEntryRefTags.krtComplexForm && reference.ComponentLexemesRS.Count > 0) return false;
        }
        foreach (var sense in entry.AllSenses)
            if (HasText(sense.Gloss) || HasText(sense.Definition)) return false;
        foreach (var msa in entry.MorphoSyntaxAnalysesOC)
        {
            if (msa is not IMoStemMsa stem) return false;
            if (stem.PartOfSpeechRA is not null || stem.InflectionClassRA is not null) return false;
            if (stem.MsFeaturesOA is { FeatureSpecsOC.Count: > 0 } || stem.ProdRestrictRC.Count > 0) return false;
        }
        return true;
    }

    private static bool HasText(IMultiAccessorBase field)
    {
        foreach (var ws in field.AvailableWritingSystemIds)
        {
            var text = field.get_String(ws).Text;
            if (!string.IsNullOrWhiteSpace(text) && text != "***") return true;
        }
        return false;
    }

    private static List<IMoForm> AllForms(ILexEntry entry) => [.. entry.LexemeFormOA is { } lexeme ? entry.AlternateFormsOS.Prepend(lexeme) : entry.AlternateFormsOS];

    private static List<IMoForm> Forms(ILexEntry entry) => AllForms(entry);

    private IEnumerable<string> FormTexts(ILexEntry entry)
    {
        if (entry.HeadWord?.Text is { Length: > 0 } headword) yield return headword;
        foreach (var form in AllForms(entry))
            if (LexiconReader.FormText(cache, form) is { Length: > 0 } text) yield return text;
    }

    // A class also matches by its ancestors' names, abbreviations and ids.
    private IEnumerable<string> ClassAliases(IMoInflClass inflectionClass)
    {
        for (ICmObject? current = inflectionClass; current is IMoInflClass candidate; current = candidate.Owner)
        {
            if (LexiconReader.Text(cache, candidate.Name) is { Length: > 0 } name) yield return name;
            if (LexiconReader.Text(cache, candidate.Abbreviation) is { Length: > 0 } abbreviation) yield return abbreviation;
            yield return Id(candidate);
        }
    }

    private static string Search(IEnumerable<string?> texts) =>
        string.Join('\n', texts.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => SubjectFilterRules.Fold(text!)));

    private string Gloss(ILexSense sense) => WritingSystemTextReader.BestAnalysis(cache, sense.Gloss).Text ?? "";

    private string? Best(IMultiAccessorBase text) => WritingSystemTextReader.BestAnalysis(cache, text).Text is { Length: > 0 } best ? best : null;

    private string? Name(ICmPossibility item)
    {
        if (!_names.TryGetValue(item.Guid, out var name)) _names[item.Guid] = name = LexiconReader.Text(cache, item.Name);
        return name;
    }

    private string? Name(IMoInflClass item) => LexiconReader.Text(cache, item.Name);

    private static JsonNode? Joined(IReadOnlyList<string> items) => items.Count == 0 ? null : string.Join("|", items);

    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;
}
