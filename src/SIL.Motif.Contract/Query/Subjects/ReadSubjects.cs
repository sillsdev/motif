namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>The subjects of <c>motif query</c> that read the LibLCM objects of a grammar project, with their columns.</summary>
public static class ReadSubjects
{
    private static readonly IReadOnlyList<string> Booleans = ["true", "false"];
    private static readonly IReadOnlyList<string> WordParseStates = [.. SIL.Motif.Contract.Query.Readings.ReadingStates.All, "absent"];
    private static readonly IReadOnlyList<string> WordListParseStates =
        [.. WordParseStates, CorpusParseStates.Approved, CorpusParseStates.Unparsed];
    private static readonly IReadOnlyList<string> MsaKinds =
        ["stem", "inflectional", "derivational", "MoUnclassifiedAffixMsa", "MoDerivStepMsa"];

    private static SubjectColumn Text(string name, string doc, IReadOnlyList<string>? values = null) =>
        new(name, SubjectColumnKind.Text, doc, Values: values);

    private static SubjectColumn Many(string name, string doc, IReadOnlyList<string>? values = null) =>
        new(name, SubjectColumnKind.Multi, doc, Values: values);

    private static SubjectColumn Count(string name, string doc) => new(name, SubjectColumnKind.Number, doc);

    private static SubjectColumn Date(string name, string doc) => new(name, SubjectColumnKind.Date, doc);

    private static SubjectColumn Preset(string name, string doc, SubjectColumnKind kind = SubjectColumnKind.Multi) => new(name, kind, doc, Preset: true);

    private static SubjectColumn WordColumn(string name, SubjectColumnKind kind, string doc, bool selectable = true, bool filterable = true,
        bool groupable = true, bool sortable = false, string? engineName = null, bool template = false, IReadOnlyList<string>? values = null) =>
        new(name, kind, doc, Preset: false, Selectable: selectable, Filterable: filterable, Groupable: groupable, Sortable: sortable, EngineName: engineName, Template: template, Values: values);

    private static SubjectColumn WordText(string name, string doc, bool selectable = true, bool filterable = true, bool groupable = true,
        bool sortable = false, string? engineName = null, bool template = false, IReadOnlyList<string>? values = null) =>
        WordColumn(name, SubjectColumnKind.Text, doc, selectable, filterable, groupable, sortable, engineName, template, values);

    private static SubjectColumn WordMany(string name, string doc, bool filterable = true, bool groupable = true) =>
        WordColumn(name, SubjectColumnKind.Multi, doc, filterable: filterable, groupable: groupable);

    private static SubjectColumn WordCount(string name, string doc, bool filterable = true, bool groupable = true, bool sortable = false) =>
        WordColumn(name, SubjectColumnKind.Number, doc, filterable: filterable, groupable: groupable, sortable: sortable);

    /// <summary>Lexical entries: one row per ILexEntry.</summary>
    public static readonly SubjectDescriptor Entries = new("entries", "ILexEntry", "One row per lexical entry, with its morph type, categories, classes and first gloss. Also reads form@<ws> (the forms in one vernacular writing system, such as form@ta), lexeme-form@<ws>, citation-form@<ws>, pronunciation@<ws> (the Pronunciation field in one writing system, such as pronunciation@etu-fonipa) and, with --select, +forms@<ws>. Also reads the project's FieldWorks custom fields on entries as custom:<name>.",
    [
        Text("id", "The entry's canonical id."),
        Text("headword", "ILexEntry.HeadWord, which ends in the homograph number when the form is shared (ekát1, ekát2)."),
        Text("lexeme-form", "IMoForm.Form of the lexeme form in the first writing system, in id order, that has one; it carries no homograph number, so every homograph of a form matches; lexeme-form@<ws> reads one writing system."),
        Text("citation-form", "ILexEntry.CitationForm in the first writing system, in id order, that has one, with no homograph number; citation-form@<ws> reads one writing system."),
        Text("shape", "The consonant (C) and vowel (V) shape of the lexeme form, segmented with the grapheme codes of the project's phonemes in the writing system the form is written in (single code points when it has none, and the answer then warns); other characters stay as written; \"shape is CVCV\" and --group shape count syllable shapes. Tone class is not a column: a project that keeps it in a custom field reads it with that field."),
        Count("syllables", "The number of vowels of the lexeme form's shape, which counts its syllables."),
        Text("morph-type", "The morph type of the lexeme form."),
        Many("category", "The category of each analysis; a derivation names its source and target."),
        Many("class", "The inflection class of each analysis or affix form (InflectionClassesRC); a class also matches by its abbreviation, id and ancestors."),
        Text("gloss", "The gloss of the first sense."),
        Text("has-gloss", "true when some sense has a gloss.", Booleans),
        Count("used-by", "How many slots and templates an inflectional analysis of the entry reaches."),
        Many("form", "The lexeme form and every alternate form, and the headword."),
        Many("environment", "The string form of every environment of every allomorph."),
        Many("stem-name", "The stem name of every stem allomorph."),
        Many("slot", "The affix slots the entry's inflectional analyses fill, by id and name."),
        Many("template", "The templates that list those slots, by id and name."),
        Many("glosses", "The gloss of every sense."),
        Text("search", "The headword, glosses and alternate forms folded to lower case without diacritics; test with ~."),
        Text("affix", "true when the lexeme form is an affix form.", Booleans),
        Text("redundant", "true when another stem plus a derivational affix spells this stem's lexeme form (a redundant stem); an affix entry is never redundant.", Booleans),
        Many("redundant-of", "The ids of the base entries that spell it with a derivational affix."),
        Text("redundancy", "The strongest candidate: strong (the base's category fits the affix's From category, the stem's fits its To category and the stem's gloss contains the base's), category (both categories fit) or form (spelling only).", ["strong", "category", "form"]),
        Many("guide", "The Guide sections whose Discussion links this object or an object that owns it, each {id, number, title}; test with is a section id or section number, and exists. Read from the Guide of the state read."),
        Many("origin", "The applied Proposal that created or last changed the entry or an object it owns, as {id, proposal, composer, applied}: composer is the catalog verb that made the change (unknown for a Proposal applied before composers were kept) and applied is when its Receipt was recorded. Joined from the project's Receipts, so it needs --project; empty when no applied Proposal touched the entry, and test with is a Proposal id or composer, and exists."),
        Many("component", "The id of each entry or sense the entry is built from as a complex form (ILexEntryRef.ComponentLexemesRS of its complex-form references), in order; a variant link is not one. A sense component also matches by the id of its entry, so test with has, such as --where 'component has <stemId> and component has <affixId>', which finds every entry that links those parts and may also find an entry that links more, or whose separate references hold them between them; a sense component shows the sense's id, so check a hit before you treat it as the same word. Empty when the entry has no complex-form link."),
        Many("complex-form-type", "The name of each type of the entry's complex-form references (ILexEntryRef.ComplexEntryTypesRS), such as Derivative or Compound."),
        Text("abstract", "true when the lexeme form is marked abstract (IMoForm.IsAbstract), so the parser does not load that form.", Booleans),
        Text("stub", "true when the entry has no variant or complex-form reference, no sense (including subsenses) with a gloss or definition in any writing system, and no analysis beyond a bare stem MSA (no part of speech, inflection class, features or exception features). Derived structurally; FieldWorks stores no import-stub flag. Combine with origin (such as origin is import) to narrow to entries touched by Motif's import verb.", Booleans),
        Preset("bases", "Each candidate as {base, baseForm, affix, affixForm, direction, categoryCheck, glossMatch}, strongest first; direction is suffix or prefix by the affix's morph type, categoryCheck is match, open, from-only, to-only or mismatch. Allomorph environments are not checked.", SubjectColumnKind.Multi),
        Text("bibliography", "ILexEntry.Bibliography in the best analysis writing system; test with ~, such as --where 'bibliography ~ \"kaikki@\"'."),
        Date("created", "ILexEntry.DateCreated as UTC ISO 8601 ending in Z; filter with before, after, <, >, <= or >=, and order with --sort created[:desc]."),
        Date("modified", "ILexEntry.DateModified as UTC ISO 8601 ending in Z; filter with before, after, <, >, <= or >=, and order with --sort modified[:desc]."),
        Preset("senses", "Each sense as a senses row without entry."),
        Preset("forms", "Each lexeme, alternate and variant form with its environments, classes and stem name; with --in a word source, also attested {types, tokens, onlyViaTypes, onlyViaTokens}, the words whose parse uses the form."),
        Preset("msas", "Each analysis as an msas row without entry."),
        Preset("environments", "Every environment of every allomorph, each as {id, name}."),
        Preset("guid", "The entry's guid."),
    ], ["id", "headword", "morph-type", "category", "class", "gloss", "has-gloss", "used-by"], "headword", "motif query entries --project <fwdata>");

    /// <summary>Analyses: one row per IMoMorphSynAnalysis.</summary>
    public static readonly SubjectDescriptor Msas = new("msas", "IMoMorphSynAnalysis", "One row per morpho-syntactic analysis, with its kind, category, class, slots and features.",
    [
        Text("id", "The analysis's canonical id."),
        Text("entry", "The id of the entry that owns it."),
        Text("kind", "stem, inflectional, derivational, MoUnclassifiedAffixMsa or MoDerivStepMsa.", MsaKinds),
        Text("category", "The category; a derivation's source."),
        Text("class", "The inflection class; a derivation's source class."),
        Many("slots", "The affix slots an inflectional analysis fills, each {id, name}."),
        Text("features", "The inflection features in bracketed FieldWorks notation."),
        Text("exception-features", "The exception features in bracketed FieldWorks notation."),
        Text("headword", "The owning entry's headword."),
        Text("to-category", "A derivation's target category."),
        Text("to-class", "A derivation's target inflection class."),
        Text("features-id", "The canonical id of the feature structure that features shows, the featStruc a compose-author-feature-value or compose-remove-feature-value call names; null when the analysis has none."),
        Text("to-features-id", "A derivation's ToMsFeatures structure id, the featStruc of side: to; null when it has none."),
        Text("to-features", "A derivation's ToMsFeatures in bracketed FieldWorks notation."),
        Many("guide", "The Guide sections whose Discussion links this object or an object that owns it, each {id, number, title}; test with is a section id or section number, and exists. Read from the Guide of the state read."),
        Preset("guid", "The analysis's guid.", SubjectColumnKind.Text),
    ], ["id", "entry", "kind", "category", "class", "slots", "features", "exception-features"], "id", "motif query msas --project <fwdata>");

    /// <summary>Senses: one row per ILexSense.</summary>
    public static readonly SubjectDescriptor Senses = new("senses", "ILexSense", "One row per sense, with its analysis, gloss and outline number.",
    [
        Text("id", "The sense's canonical id."),
        Text("entry", "The id of the entry that owns it."),
        Text("msa", "The id of the analysis the sense names."),
        Text("gloss", "The best analysis-language gloss."),
        Text("definition", "ILexSense.Definition in the best analysis writing system, as gloss is, whole; test with ~. Not a default column."),
        Text("outline", "ILexSense.LexSenseOutline, such as 1.2."),
        Text("headword", "The owning entry's headword."),
        Text("category", "The category of the sense's analysis."),
        Text("search", "The headword and gloss folded to lower case without diacritics; test with ~."),
        Text("bibliography", "ILexSense.Bibliography in the best analysis writing system; test with ~."),
        Text("source", "ILexSense.Source, a single string; test with ~."),
        Many("guide", "The Guide sections whose Discussion links this object or an object that owns it, each {id, number, title}; test with is a section id or section number, and exists. Read from the Guide of the state read."),
        Preset("guid", "The sense's guid.", SubjectColumnKind.Text),
    ], ["id", "entry", "msa", "gloss", "outline"], "entry", "motif query senses --project <fwdata>");

    /// <summary>The kinds of grammar object the objects subject reads, as its class column spells them.</summary>
    public static readonly IReadOnlyList<string> ObjectClasses =
    [
        "phoneme", "natural_class", "environment", "part_of_speech", "inflection_feature", "phonological_rule", "affix_template",
        "affix_slot", "inflection_class", "phonological_feature", "stratum", "morph_type", "exception_feature", "stem_name", "compound_rule", "adhoc_prohibition",
        "variant_type",
    ];

    /// <summary>Grammar objects: one row per phoneme, class, environment, category, feature, rule, template, slot, stratum, morph type, stem name, compound rule, ad hoc prohibition or variant type.</summary>
    public static readonly SubjectDescriptor Objects = new("objects", "ICmObject", "One row per grammar object of the project: phonology, categories, features, templates, slots, rules, compound rules, ad hoc prohibitions and variant types.",
    [
        Text("id", "The object's canonical id."),
        Text("class", "The kind of grammar object: " + string.Join(", ", ObjectClasses) + "."),
        Text("liblcm-class", "The LibLCM class name, such as PhEnvironment."),
        Text("label", "The object's name."),
        Text("abbreviation", "The object's abbreviation."),
        Text("graphemes", "A phoneme's letters: the written form of each of its codes, the default vernacular writing system's bare and any other as <ws>: <text>, separated by ' / '. A dependent vowel sign and an independent vowel can share a label and differ here."),
        Text("parent", "The name of the owning category, class, variant type or feature value that holds it."),
        Text("notation", "An environment's string form, or a phonological rule written as input → output / left _ right with every right-hand side."),
        Text("whole-word", "true for an environment that anchors a word boundary on both sides of the target.", Booleans),
        Many("features", "A phoneme's phonological features or an irregularly inflected variant type's inflection features, one name:value entry each, such as voice:+ or Case:ACC; test with has, such as --where 'features has voice:+'. A blank value shows as name:*; quote a name with a space or comma. Empty when it has none; null for any other object."),
        Many("members", "A natural class's members, one entry each: the phoneme names of a segment class in name order, or the defining name:value features of a feature-defined class (a blank value shows as name:*); or a closed inflection feature's values, each {id, name, abbreviation} in name order (empty when it has none; null for a non-closed feature); test with has, such as --where 'members has b' or --where 'members has <value-id>'. Null for any other object."),
        Count("member-count", "How many phonemes a segment natural class lists, or how many morphemes or allomorphs an ad hoc prohibition names (its first and its rest)."),
        Count("adjacency", "An ad hoc prohibition's adjacency, the integer FieldWorks stores: 0 anywhere, 1 somewhere-to-right (HCLoader SomewhereToLeft), 2 somewhere-to-left (HCLoader SomewhereToRight), 3 adjacent-to-right (HCLoader AdjacentToLeft), 4 adjacent-to-left (HCLoader AdjacentToRight); Motif names where first sits relative to rest, while HCLoader names where rest sits relative to first; null for any other object."),
        Text("member-ids", "An ad hoc prohibition's members in order, first then rest, as canonical ids separated by ', ': allomorph ids for an allomorph prohibition, morpheme (MSA) ids for a morpheme prohibition; null for any other object."),
        Text("member-labels", "The same members as readable names, separated by ', ': a form's text with its entry's headword, or an analysis's entry headword and kind."),
        Many("slots", "An affix template's slots in word order (prefix slots outermost first, then [stem], then suffix slots), or an irregularly inflected variant type's slots in name order; test with has, such as --where 'slots has Tense'. Null for any other object."),
        Many("subclasses", "An inflection class's direct subclasses, as names (canonical id when unnamed); empty when it has none; null for any other object."),
        Count("stem-count", "How many stem analyses directly name an inflection class (not counting subclasses or compound-rule analyses); null for any other object."),
        Text("default-inflection-class", "A part of speech's default inflection class name (DefaultInflectionClassRA; canonical id when unnamed); null when unset or for any other object."),
        Count("uses", "How many objects refer to it."),
        Text("kind", "A compound rule's kind: endo (endocentric, MoEndoCompound) or exo (exocentric, MoExoCompound); null for any other object.", ["endo", "exo"]),
        Text("left-category", "A compound rule's left member: the category it requires."),
        Text("left-class", "A compound rule's left member: the inflection class it requires."),
        Text("right-category", "A compound rule's right member: the category it requires."),
        Text("right-class", "A compound rule's right member: the inflection class it requires."),
        Text("result-category", "A compound rule's result: an exocentric rule's own category, or an endocentric rule's overriding category; null when an endocentric rule has none and the head's category stands."),
        Text("result-class", "A compound rule's result inflection class, with the same nulls as result-category."),
        Text("headedness", "An endocentric compound rule's head member, left or right; null for an exocentric rule, which has none.", ["left", "right"]),
        Text("disabled", "true when the compound rule or ad hoc prohibition is switched off, false when it is on; null for any other object.", Booleans),
        Count("max-apps", "How many times an endocentric compound rule may apply to one word, 1 unless the project says otherwise; null for an exocentric rule, which applies once, and for any other object."),
        Count("max-roots", "On a compound rule's row, the project's setting for how many stems one word may hold, the same on every rule; null when the project sets none, which the parser reads as 2, and for any other object."),
        Text("stratum", "A compound rule's stratum, when it names one."),
        Text("inflect-before-compounding", "true when the compound rule lets its non-head take a non-final inflectional template before compounding (FieldWorks LT-22721), false when it does not; null for any other object. Recorded in the project's parser settings and off by default; with it on, parsing the grammar takes longer and a screen answers undecided for it.", Booleans),
        Text("derive-before-compounding", "true when the compound rule lets its non-head take derivational affixes before compounding (sillsdev/machine#676), false when it does not; null for any other object. Recorded and costing as inflect-before-compounding is.", Booleans),
        Many("guide", "The Guide sections whose Discussion links this object or an object that owns it, each {id, number, title}; test with is a section id or section number, and exists. Read from the Guide of the state read."),
        Preset("link", "The silfw: link that opens the object in FieldWorks, at its nearest owner a tool lists; null when no tool lists it, or when the read has no project name.", SubjectColumnKind.Text),
        Preset("detail", "The full grammar item of the object, with its kind-specific fields.", SubjectColumnKind.Text),
        Preset("guid", "The object's guid.", SubjectColumnKind.Text),
    ], ["id", "class", "label", "graphemes", "abbreviation", "slots", "uses"], "label", "motif query objects --project <fwdata>");

    /// <summary>Uses: one row per object that refers to a grammar object.</summary>
    public static readonly SubjectDescriptor Uses = new("uses", "ICmObject", "One row per object that refers to a grammar object, with the role the reference plays.",
    [
        Text("target-kind", "The kind of grammar object referred to: " + string.Join(", ", ObjectClasses) + "."),
        Text("target", "The referred-to object's canonical id."),
        Text("target-label", "The referred-to object's name."),
        Text("user-kind", "The LibLCM class of the object that refers to it, such as MoStemAllomorph."),
        Text("user", "The referring object's canonical id."),
        Text("role", "How it is used: the target kind, with from- or to- for a derivation's categories and classes."),
        Text("owner", "The entry or rule that holds the referring object."),
        Text("owner-label", "The owning entry's headword, or the owning rule's name."),
    ], ["target-kind", "target", "user-kind", "user", "role", "owner"], "target", "motif query uses --project <fwdata> --where 'target-kind is environment'");

    /// <summary>Words: one row per word type of a corpus, a word list or the project's Texts.</summary>
    public static readonly SubjectDescriptor Words = new("words", "word type", "One row per word type of the source, with its tokens and, at a grammar state, its parse; --vs, --twin and the estimate states add columns.",
    [
        WordText("form", "The word as the source spells it.", sortable: true),
        WordCount("tokens", "How often the word occurs.", sortable: true),
        WordText("shape", "The word's consonant and vowel shape, such as CVCV; segmented with the grapheme codes of the project's phonemes when --project is given, else as single code points (the answer then warns); the same segmentation as entries."),
        WordCount("syllables", "The syllable count: the vowels of the shape."),
        WordText("fold", "The word folded to lower case without diacritics; a where or group column, not shown in rows.", selectable: false),
        WordText("initial:n", "The first n segments, such as initial:2; a where or group column, not shown in rows.", selectable: false, template: true),
        WordText("final:n", "The last n segments, such as final:2; a where or group column, not shown in rows.", selectable: false, template: true),
        WordText("parse.state", "The parse at --at: parsed, capped, timed-out, none or failed; absent when the form is not in the parse index; failed when the parse ran but gave no answer for the word; null without --at unless the word list carries one (headed TSV lists also use approved or unparsed).", sortable: true, values: WordListParseStates),
        WordCount("readings", "How many readings the grammar at --at gives the word (a count, null without --at). Use +parse to list the readings themselves.", sortable: true),
        WordText("cause", "Why a word with two or more readings has them: " + string.Join(", ", SIL.Motif.Contract.Query.Readings.ReadingCause.All) + "; absent for a word with fewer than two readings; needs --at and the project.", values: SIL.Motif.Contract.Query.Readings.ReadingCause.All),
        WordText("cause.detail", "For cause same-segmentation, whether the differing morphs are stems, affixes or mixed; absent otherwise.", values: [SIL.Motif.Contract.Query.Readings.ReadingCause.Stems, SIL.Motif.Contract.Query.Readings.ReadingCause.Affixes, SIL.Motif.Contract.Query.Readings.ReadingCause.Mixed]),
        WordMany("morph-seq", "The distinct morph sequences of the word's readings, each as text/gloss per morph joined by ' + '; a word with two sequences is listed in both of a --group morph-seq, so the groups' types add up to more than the matches."),
        WordText("built", "Whether every reading of the word is built from parts: derived, compound, or mixed; null when there are no readings, any morph has an unknown analysis, or any reading is neither derived nor compound. A clitic FieldWorks stores with a stem analysis counts as a stem; MoDerivStepMsa and MoUnclassifiedAffixMsa map to affix, not derivational. Needs --at and the project.", values: SIL.Motif.Contract.Query.Readings.BuiltKinds.All),
        WordMany("parts-gloss", "Span-free gloss sequence for each distinct reading (part + part): GlossLabel, else Headword, else ListedForm, else short MSA id. Needs --at and the project."),
        WordText("whole-entry", "true when a non-affix LexEntry in the queried state's lexicon names the word (CitationForm, LexemeForm, or non-affix AlternateForms in CurVernWss, abstract or non-abstract), matched directly or via the state's lowercase rule; false otherwise. Needs --project or a .fwdata --at.", values: Booleans),
        WordText("stub-only", "true when the word has at least one reading and every reading uses at least one stub entry (no variant or complex-form reference, no gloss or definition in any writing system, and no analysis beyond a bare stem MSA); false when unparsed (zero readings) or when any reading uses no stub entry; null when not parsed (such as under --max-words). Derived structurally; FieldWorks stores no import-stub flag. Needs --at and the project.", values: Booleans),
        WordText("dictionary-meaning", "The headword's meaning from --dictionary <file> (NFC; duplicate headwords joined with '; '), or null when absent. Refused if referenced without --dictionary.", groupable: false),
        WordText("ambiguity", "For a word with two or more readings, what is left of each reading after the morphs every reading shares (the same morph at the same span) are removed, each as form.gloss in surface order, the alternatives in canonical order joined by ' | ', so equal values are the same ambiguity pattern; absent for a word with fewer than two readings or whose readings differ only in allomorph; needs --at and the project."),
        WordMany("ambiguity.ids", "The identities behind ambiguity, one value per alternative in the same order: the analysis (MSA) id of each affix, the entry and analysis id of each stem, morphs joined by a space; needs --at and the project."),
        WordColumn("stem", SubjectColumnKind.Multi, "The stem of each distinct reading, as headword/gloss (the headword carries its homograph number): every morph whose analysis is a stem, so a derived stem shows as its root plus the derivational affix and a compound reading gives two values; a reading with no stem morph, and a word with no parse, group under (none); a word counts under each of its values; a where and group column, not shown in rows; needs --at and the project.", selectable: false),
        WordColumn("stem-allomorph", SubjectColumnKind.Multi, "The allomorph of the stem that each distinct reading used, as headword/gloss:form with the form as the project lists the allomorph, or headword/gloss:~text with the surface text (the allomorph id when unplaced) when the project lists no form; a word counts once per distinct stem allomorph among its readings, so --group stem-allomorph gives each stem allomorph's types and tokens; a where and group column, not shown in rows; needs --at and the project.", selectable: false),
        WordColumn("stem-next", SubjectColumnKind.Multi, "The stem allomorph with the morph after it, as headword/gloss:form + text/gloss, or (end) when the stem is last, so --group stem-next counts each allomorph per following suffix; in a compound the morph after the first stem is the second stem; a where and group column, not shown in rows; needs --at and the project.", selectable: false),
        WordColumn("stem-prev", SubjectColumnKind.Multi, "The morph before the stem and the stem allomorph, as text/gloss + headword/gloss:form, or (start) when the stem is first, so --group stem-prev counts each allomorph per preceding prefix; a where and group column, not shown in rows; needs --at and the project.", selectable: false),
        WordMany("pattern", "The approved ambiguity patterns (query guide --select +patterns) that cover the word, each by its canonical id; empty for a word no pattern covers. A pattern covers a word when the alternatives of its ambiguity signature are exactly the pattern's forms (same analyses, same order) and the word meets the pattern's narrowing: every reading has a morph whose analysis carries the narrowing category, inflection class or slot. Only a pattern that reads ok counts. A row column only: select it, not where, group or sort; needs --at and --project, and reads the Guide of the state --at names.", filterable: false, groupable: false),
        WordText("change.kind", "With --vs: the one kind of change from --vs to --at, one of " + string.Join(", ", SIL.Motif.Contract.Query.Corpus.BaselineSet.Kinds) + "; precedence and meanings in query-corpus-forms help.", sortable: true, values: SIL.Motif.Contract.Query.Corpus.BaselineSet.Kinds),
        WordText("vs.parse.state", "The parse state at --vs.", values: WordParseStates),
        WordCount("vs.readings", "The reading count at --vs."),
        WordText("twin.form", "With --twin: the word rewritten by the template; twin2 and later name the later templates."),
        WordCount("twin.tokens", "The twin's tokens in the source."),
        WordText("twin.in-corpus", "true when the twin is a word of the source.", engineName: "twin.inCorpus", values: Booleans),
        WordText("twin.parse.state", "The twin's parse state.", values: WordParseStates),
        WordCount("twin.readings", "The twin's reading count."),
        WordText("outcome", "At retire: or draft:, what the change does to the word: lost, reduced, capped or failed; null when unaffected.", filterable: false, groupable: false, sortable: true),
        WordCount("readings-via", "At retire: the readings that use the retired objects.", filterable: false, groupable: false),
        WordCount("readings-other", "At retire: the readings that do not.", filterable: false, groupable: false),
        WordMany("alternative", "At retire: for a reduced word, the readings that remain.", filterable: false, groupable: false),
        WordMany("operations", "At draft: the Draft operations whose route the word runs through.", filterable: false, groupable: false),
        WordText("in-corpus", "With --vs approved: true when the approved word is in the source.", filterable: false, groupable: false, engineName: "inCorpus"),
        WordMany("kept", "With --vs approved: approved readings the grammar produces.", filterable: false, groupable: false),
        WordMany("missing", "With --vs approved: approved readings the grammar does not produce.", filterable: false, groupable: false),
        WordMany("extra", "With --vs approved: produced readings that are not approved.", filterable: false, groupable: false),
        WordText("all-approved-kept", "With --vs approved: true when no approved reading is missing.", filterable: false, groupable: false),
        WordText("no-extras", "With --vs approved: true when no produced reading is unapproved.", filterable: false, groupable: false),
        WordText("disposition", "The category of the word type's standing disposition (other-language, abbreviation, numeral, non-word or misspelling); absent when it has none; needs --project; test it with exists.", values: SIL.Motif.Contract.Dispositions.DispositionCategories.Names),
        WordMany("matches", "Where each phon or env predicate of --where matched the word; added when the where has one.", filterable: false, groupable: false),
        WordMany("realizes", "The variants of each realizes predicate the word carries; added when the where has one.", filterable: false),
        WordMany("guide", "The Guide sections that link a wordform spelled like the word, or whose evidence names it, each {id, number, title}; test with is a section id or section number, and exists; needs --project, and reads the Guide of the state --at names: the Baseline (the default), a Proposal id (the Guide as the Proposal would leave it), trial:<jobId> (the Trial's frozen copy) or file: (draft: and retire: hold no Guide and are refused as guide.at-baseline-only).", groupable: false),
        Preset("analyses", "The word's stored analyses in the project's current Baseline: each with its opinion (approved, disapproved or candidate), its id, how many positions in Texts use it (occurrences) and its morphs as form, gloss, category and link; the row also gets inFieldWorks (the Baseline holds a wordform with this spelling), wordLink (the Word Analyses link, absent when several wordforms share the spelling) and scriptSpelling (the spelling in the other vernacular writing system), and the answer gets baseline (the token and times) and isStale (the save is newer than the Baseline); needs --project and form in --select; read for the rows of the page only.", SubjectColumnKind.Multi),
        Preset("positions", "Where Texts use each stored analysis of the word, per analysis id as <segment guid>:<index> (the segment guid is the durable container); a page lists at most 12 per analysis and --out lists all, occurrences in analyses is the full count; needs --project and form in --select.", SubjectColumnKind.Multi),
        Preset("parse", "The grammar's parse of the word at --at as one object: state (parsed, none, capped, timed-out, unsegmentable, failed or absent), complete (false when readings may be missing), surface (the word in NFD lower case, which every span indexes in UTF-16 code units) and readings, each {approved (true when a person approved the reading in the project), morphs: [...], occurrences, unattributed: [{start, end, reason}] (the runs no morph owns; left out when none)}. morphs name a repeated ending once; occurrences lists the lists of {allomorph, msa, inflType, guessed} with every repeat kept (several when the parser gave several), and is missing when the parse did not record them, so morphs may then stand for more. A morph is {allomorph, msa (ids), inflType, slot, guessed (the text guessed for a root the lexicon does not list), text (its surface text, null when its place is unknown), spans: [{start, end}] (one for an ordinary morph, several for an infix or circumfix, [] for a zero morph or one a rule deleted, null with spanReason when the place is unknown), lexicon}; morphs stay in morpheme order whatever their spans. lexicon is {status: found, entry, headword, kind, morphType, category (fromCategory and toCategory for a derivational one), listedForm (the allomorph's form exactly as the project writes it in its default vernacular writing system, null when blank: it tells a zero morph from a deleted one), senses: [{id, glosses: {ws: text, null when the sense has none there}}] (every sense of the entry that uses the analysis; none when it has none)} or {status: not-found} when the lexicon read has no such analysis. Glosses come in the project's default analysis writing system; +parse@<ws> names one, and naming it again adds another. Needs --at, --project and form in --select; a page cuts to the 8 KB budget like any rows, and --out jsonl writes a header line (type header: the offsets, the writing systems and the lexicon file read, with state parse-state when it is the grammar state's own file and project when it is the project, which may have moved on) before the rows (type row).", SubjectColumnKind.Multi),
    ], ["form", "tokens"], "tokens", "motif query words --in corpus:<words.tsv> --where 'tokens > 5'");

    /// <summary>The ways a Trial's Reading changes are classified, as the readings subject's change column spells them.</summary>
    public static readonly IReadOnlyList<string> ReadingChanges = SIL.Motif.Contract.Review.ReadingDeltaClasses.All;

    /// <summary>Readings: one row per Reading a Trial retired, added or changed in sense resolution, or saved in a stored Assessment.</summary>
    public static readonly SubjectDescriptor Readings = new("readings", "WfiAnalysis", "One row per Reading of a Trial's measured words that the change retired, added or changed in sense resolution (--in trial:<jobId>), or per saved Reading of a stored Assessment (--in assessment:<id>), with its signature of morphs.",
    [
        Text("word", "The measured spelling, in NFC."),
        Text("case", "The Trial case the spelling belongs to."),
        Text("signature", "The Reading as an ordered list of morph objects, each with entryId, msaId, allomorphId, senseId and features; a group counts its entries in order."),
        Many("repeats", "For a Reading with a repeated ending, each of its morph lists with every repeat kept, as entry ids joined by \" + \"; signature names the ending once and is what rows are grouped and counted by. Left out of every other row.") with { OmittedWhenEmpty = true },
        Count("count", "The copies of this Reading on its side; equal Readings count once."),
        Text("side", "retired for a Reading only the Baseline parses, added for one only the Trial copy parses; a sense change has no side.", ["retired", "added"]),
        Text("bucket", "retired, added or sense: the side of the Reading, or sense for a Reading that changed only in sense resolution.", ["retired", "added", "sense"]),
        Many("change", "The classes of the word: " + string.Join(", ", ReadingChanges) + ".", ReadingChanges),
        Text("mechanism", "What changed the Reading, by the closest Reading on the other side.", SIL.Motif.Contract.Review.ReadingMechanisms.All),
        Text("sense-before", "For a sense change, the Reading before, as a list of morph objects."),
        Text("sense-after", "For a sense change, the Reading after, as a list of morph objects."),
        Many("pattern", "The approved ambiguity patterns (query guide --select +patterns) that cover the Reading's word on the Reading's side (the Baseline's readings for a retired Reading, the Trial's for an added one or a sense change), each by its canonical id; empty when none does. Reads the Guide of the Trial's frozen copy."),
        Many("morph", "The entry id of each morph of the Reading, in order."),
        Many("entry", "The distinct entries the Reading names."),
        Many("slot", "The inflectional affix slots the Reading's affixes fill, read from the current Baseline."),
        Many("form-class", "The inflection classes listed directly on the affix forms of the Reading's inflectional affixes (subclasses are not expanded; stems and derivational affixes name none), by canonical id, read from the current Baseline; multi-valued like slot, so group totals can exceed the entry totals; (no class) for an unrestricted allomorph and (unknown form) for one the Baseline lacks. Group by it to read a loss by the class set of the allomorph that carried it."),
        Text("change-id", "The change's id: the sha256 of the word in NFD, the bucket and the signature; a sense change's signature is the pair."),
        Text("group", "The signature group: the sha256 of the bucket and the signature, shared by every word's change of that bucket and signature."),
        Text("alert", "The Alert the change raises, from the project's approvals and spelling marks as they stand now, or empty when it raises none."),
        Many("guide", "The Guide sections that link an entry, MSA or allomorph of the Reading (or an owner of it), or a wordform spelled like the word, or whose evidence names the word, each {id, number, title}, read from the Trial's frozen copy: the Guide as the Proposal would leave it; test with is a section id or section number, and exists; needs --project."),
    ], ["word", "case", "side", "signature", "repeats", "count", "change", "mechanism"], "word", "motif query readings --project <fwdata> --in trial:<jobId> --at trial:<jobId> --vs baseline");

    /// <summary>Affected: one row per word of the corpus a Proposal could change the parse of, by the marked screen of the Baseline and of the grammar after it.</summary>
    public static readonly SubjectDescriptor Affected = new("affected", "WfiWordform", "One row per word of every Text and every Active corpus, word-list and non-word Source that a Proposal's change could alter the parse of; every other word is certain not to change. A superset, never a sample.",
    [
        Text("form", "The word as it is spelled in the set: NFD, so the rows of a set and its digest agree on one normalization."),
        Many("source", "Where the word is read: texts for a wordform of the project, corpus for a word of an Active corpus or word-list Source, non-word for a word of a non-word Source, operation for a word a change names.", ["texts", "corpus", "non-word", "operation"]),
        Many("sources", "The id of each registered Source the word is read from, as `motif source list` shows it; empty for a Text word that no Source holds."),
        Many("objects", "The marked queries that reach the word, each named <operationId>/<objectId>; empty when the word is in the set by a fallback."),
        Text("fallback", "Why the word is in the set without a marked answer: screen-unavailable (also a screen run that timed out, was parser-killed, ran out of memory, was refused or did not complete, with the side in the suffix), a refused build or query, an unmarkable change, or undecided with the screen's reason."),
    ], ["form", "source", "sources", "objects", "fallback"], "form", "motif query affected --project <fwdata> --at <proposalId>");

    /// <summary>Guide sections: one row per section of the Grammar Guide, with what it links and the words its evidence names.</summary>
    public static readonly SubjectDescriptor Guide = new("guide", "Guide section", "One row per Grammar Guide section, with the objects its Discussion links (a link to an owner covers what it owns), the words its evidence names and the ambiguity patterns it owns; the other direction is the guide column of objects, entries, msas, senses, words and readings.",
    [
        Text("id", "The section's canonical id."),
        Text("number", "The section number; empty when it has none."),
        Text("title", "The section's name."),
        Text("parent", "The canonical id of the section that owns it; empty for a top-level section."),
        Count("links", "How many distinct objects its Discussion links."),
        Count("words", "How many wordforms it links."),
        Many("cites", "The canonical id of each object its Discussion links; cites is <id> also matches a section that links an owner of that object (an entry for its allomorph, analysis or sense, a category for its template, slot or class)."),
        Many("word", "The wordforms it links; test with = a word."),
        Text("reason", "With --affected: created or changed when the Proposal itself adds, edits, moves or deletes the section, reaffirmed when it reaffirms a pattern in the section, links-changed-object when it only changes an object the section links; empty otherwise.", ["created", "changed", "reaffirmed", "links-changed-object"]),
        Many("via", "With --affected: the canonical id of each object the Proposal changes or creates that the section links, owns or sits under (a created section names itself); empty otherwise."),
        Preset("cited", "Each linked object as {id, class, label}; an id the project no longer holds has class missing."),
        Count("pattern-count", "How many ambiguity patterns the section owns."),
        Many("pattern", "The canonical id of each ambiguity pattern it owns; pattern has <id>,<id> also limits +patterns to those patterns."),
        Many("pattern-state", "The state of each ambiguity pattern it owns: ok, stale (the section's claim or a linked analysis changed since the pattern was stated), dangling (a link does not resolve, or resolves to the wrong class), retired, or unreadable (a malformed block or form line, a missing stamp line, a name that lost its prefix, or fewer than two forms); test with has stale or has dangling.", ["ok", "stale", "dangling", "retired", "unreadable"]),
        Preset("patterns", "Each ambiguity pattern it owns as {id, name, by, class, at, pos, inflclass, slot, stamp, morphemes, retired, state, problems, forms}, each form {id, name, morphemes, problem}. A section with more patterns than fit the read budget ends the list with {omitted, next}: next is the call for the patterns left.", SubjectColumnKind.Multi),
    ], ["id", "number", "title", "links", "words"], "id", "motif query guide --project <fwdata> --where 'cites is <id>'");

    /// <summary>Lexical relation types: one row per ILexRefType.</summary>
    public static readonly SubjectDescriptor LexicalRelationTypes = new("lexical-relation-types", "ILexRefType", "One row per lexical relation type in the project's lexical references list (such as Synonym, Antonym, Compare, or Part-Whole), with its mapping type, directionality, and member count.",
    [
        Text("id", "The relation type's canonical id."),
        Text("name", "The relation type's name in the best analysis writing system."),
        Text("abbreviation", "The relation type's abbreviation in the best analysis writing system."),
        Text("reverse-name", "The reverse name for asymmetric relation types in the best analysis writing system."),
        Text("reverse-abbreviation", "The reverse abbreviation for asymmetric relation types in the best analysis writing system."),
        Text("mapping-type", "The LibLCM mapping type in kebab-case, such as sense-collection, entry-pair, or entry-or-sense-tree."),
        Text("target-kind", "Which targets the relation type permits: sense, entry, or entry-or-sense.", ["sense", "entry", "entry-or-sense"]),
        Text("directed", "true when target order matters (asymmetric pair, tree, unidirectional, or sequence); false for symmetric collections and pairs.", Booleans),
        Count("count", "How many lexical relation links this type currently owns."),
        Preset("guid", "The relation type's guid.", SubjectColumnKind.Text),
    ], ["id", "name", "abbreviation", "mapping-type", "target-kind", "directed", "count"], "name", "motif query lexical-relation-types --project <fwdata>");

    /// <summary>Lexical relations: one row per ILexReference.</summary>
    public static readonly SubjectDescriptor LexicalRelations = new("lexical-relations", "ILexReference", "One row per lexical relation link owned by a lexical relation type, with its type, directionality, and ordered targets.",
    [
        Text("id", "The lexical relation link's canonical id."),
        Text("type-id", "The owning lexical relation type's canonical id."),
        Text("type", "The owning lexical relation type's name."),
        Text("type-abbreviation", "The owning lexical relation type's abbreviation."),
        Text("reverse-name", "The owning type's reverse name for asymmetric relations."),
        Text("mapping-type", "The owning type's mapping type in kebab-case."),
        Text("directed", "true when target order matters; false for symmetric collections and pairs.", Booleans),
        Many("targets", "The canonical ids of the linked entries or senses in order; test with has, such as --where 'targets has <id>'."),
        Many("target-labels", "Readable labels for the linked entries or senses in order."),
        Count("target-count", "How many targets this lexical relation links."),
        Text("comment", "The relation link's comment in the best analysis writing system."),
        Preset("members", "Each target as {id, kind, label, entry} in order.", SubjectColumnKind.Multi),
        Preset("guid", "The lexical relation link's guid.", SubjectColumnKind.Text),
    ], ["id", "type", "mapping-type", "directed", "targets", "target-labels"], "type", "motif query lexical-relations --project <fwdata>");

    /// <summary>Every subject the new reader serves, by name.</summary>
    public static IReadOnlyList<SubjectDescriptor> All { get; } = [Entries, Msas, Senses, Objects, Uses, Readings, Affected, Words, Guide, LexicalRelationTypes, LexicalRelations];

    /// <summary>The subject names for prose, such as <c>entries, msas or uses</c>, generated from <see cref="All"/>.</summary>
    public static string NameList()
    {
        var names = All.Select(subject => subject.Name).ToArray();
        return string.Join(", ", names[..^1]) + " or " + names[^1];
    }

    /// <summary>The subject named <paramref name="name"/>, or null.</summary>
    public static SubjectDescriptor? Find(string name) => All.FirstOrDefault(subject => subject.Name == name);
}
