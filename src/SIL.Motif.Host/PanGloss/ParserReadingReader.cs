using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Resolves the identifiers in a parser reading — allomorph, grammatical info, inflection type — into the
/// form, gloss and category the project gives them, so a reading reads like an interlinear gloss.
/// </summary>
public static class ParserReadingReader
{
    /// <summary>
    /// Every reading in <paramref name="evidence"/>, in the project's reading order (closed class first, then
    /// lexicon order, then fewest morphemes) rather than the parser's emission order; an identifier the project does not contain
    /// shows as a short marker in place of its text rather than being dropped.
    /// </summary>
    /// <param name="closedCategories">
    /// The project's closed categories from <see cref="ClosedCategories"/>; a caller reading many words computes
    /// them once, and <see langword="null"/> computes them for this call alone.
    /// </param>
    public static IReadOnlyList<ParserReading> Read(LcmCache cache, string projectName, ParseWordEvidence evidence,
        Func<FieldWorksLinkTarget?, string?>? liveLink = null, IReadOnlySet<Guid>? closedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(projectName);
        ArgumentNullException.ThrowIfNull(evidence);
        var objects = cache.ServiceLocator.ObjectRepository;
        var mapped = evidence.Analyses
            .Select(analysis => new ParserReading(ReadMorphs(cache, objects, projectName, analysis.Morphs, liveLink))
            {
                Signature = analysis.Signature,
                SplitOfListedEntry = analysis.SplitOfListedEntry,
                Occurrences = analysis.Occurrences?
                    .Select(list => ReadMorphs(cache, objects, projectName, list, liveLink)).ToArray(),
            })
            .ToArray();
        return ReadingOrder.Order(cache, evidence.Analyses, mapped,
            closedCategories ?? ReadingOrder.ClosedCategories(cache));
    }

    /// <summary>The categories nothing in the project builds on, which order closed-class readings first.</summary>
    public static IReadOnlySet<Guid> ClosedCategories(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return ReadingOrder.ClosedCategories(cache);
    }

    /// <summary>
    /// Resolves one ordered morph list on its own — the same resolution <see cref="Read"/> applies to every
    /// analysis of a batch result, reused wherever another reader (a project's own analyses, an approved
    /// reading the parser missed) needs the identical form/gloss/category rendering.
    /// </summary>
    public static IReadOnlyList<ParserReadingMorph> ReadMorphs(
        LcmCache cache, string projectName, IReadOnlyList<ParseMorph> morphs,
        Func<FieldWorksLinkTarget?, string?>? liveLink = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(projectName);
        ArgumentNullException.ThrowIfNull(morphs);
        return ReadMorphs(cache, cache.ServiceLocator.ObjectRepository, projectName, morphs, liveLink);
    }

    private static IReadOnlyList<ParserReadingMorph> ReadMorphs(
        LcmCache cache, ICmObjectRepository objects, string projectName, IReadOnlyList<ParseMorph> morphs,
        Func<FieldWorksLinkTarget?, string?>? liveLink) =>
        morphs.Select(morph => ReadMorph(cache, objects, projectName, morph, liveLink)).ToArray();

    /// <summary>
    /// The FieldWorks object a link on <paramref name="morph"/> opens: the entry owning its allomorph, else the
    /// entry owning its grammatical info; <see langword="null"/> when the project holds neither. Every reader that
    /// links a morph uses this, so Try a Word and the Texts page always open the same object.
    /// </summary>
    public static FieldWorksLinkTarget? EntryTargetFor(LcmCache cache, ParseMorph morph)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(morph);
        return EntryTargetFor(cache, cache.ServiceLocator.ObjectRepository, morph);
    }

    private static FieldWorksLinkTarget? EntryTargetFor(LcmCache cache, ICmObjectRepository objects, ParseMorph morph)
    {
        var entry = (ICmObject?)Find<IMoForm>(objects, morph.Form)?.Owner
            ?? Find<IMoMorphSynAnalysis>(objects, morph.Msa)?.Owner;
        return entry is null ? null : FieldWorksLinks.TargetFor(cache, entry);
    }

    private static ParserReadingMorph ReadMorph(
        LcmCache cache, ICmObjectRepository objects, string projectName, ParseMorph morph,
        Func<FieldWorksLinkTarget?, string?>? liveLink)
    {
        var form = Find<IMoForm>(objects, morph.Form);
        var msa = Find<IMoMorphSynAnalysis>(objects, morph.Msa);
        var inflectionType = Find<ILexEntryInflType>(objects, morph.InflType);

        var formText = morph.GuessedString
            ?? (form is null ? Missing(morph.Form) : Marked(form));
        var glossString = msa?.Owner is ILexEntry glossOwner
            ? glossOwner.AllSenses.FirstOrDefault(sense => sense.MorphoSyntaxAnalysisRA == msa)?.Gloss.BestAnalysisAlternative
            : null;
        var gloss = glossString?.Text ?? (msa?.Owner is ILexEntry ? string.Empty : Missing(morph.Msa));
        var category = msa is null ? string.Empty : msa.InterlinearAbbr ?? string.Empty;
        var entry = (ILexEntry?)form?.Owner ?? msa?.Owner as ILexEntry;
        return new ParserReadingMorph(
            formText,
            gloss == "***" ? string.Empty : gloss,
            category,
            inflectionType?.Abbreviation.BestAnalysisAlternative.Text,
            morph.GuessedString is not null,
            (liveLink ?? (target => FieldWorksLinks.ForTarget(projectName, target)))(EntryTargetFor(cache, objects, morph)))
        {
            FormWritingSystem = morph.GuessedString is null
                ? WritingSystemTextReader.SingleId(cache, form?.Form.VernacularDefaultWritingSystem) : null,
            GlossWritingSystem = WritingSystemTextReader.SingleId(cache, glossString),
            CategoryWritingSystem = WritingSystemTextReader.SingleId(cache, msa?.InterlinearAbbrTSS),
            InflectionTypeWritingSystem = WritingSystemTextReader.SingleId(cache, inflectionType?.Abbreviation.BestAnalysisAlternative),
            EntryWritingSystem = WritingSystemTextReader.SingleId(cache, entry?.LexemeFormOA?.Form.VernacularDefaultWritingSystem),
            Entry = entry?.LexemeFormOA is { } lexemeForm ? Marked(lexemeForm) : null,
            ScriptForm = morph.GuessedString is null && form is not null ? ScriptMarked(cache, form) : null,
            AllomorphId = IdOf(morph.Form),
            GrammaticalInfoId = IdOf(morph.Msa),
        };
    }

    private static string? IdOf(string? id) => Guid.TryParse(id, out var guid) ? guid.ToString("D") : null;

    private static T? Find<T>(ICmObjectRepository objects, string? id) where T : class, ICmObject =>
        Guid.TryParse(id, out var guid) && objects.TryGetObject(guid, out var found) ? found as T : null;

    private static string Marked(IMoForm form)
    {
        var text = form.Form.VernacularDefaultWritingSystem.Text ?? string.Empty;
        var type = form.MorphTypeRA;
        return type is null ? text : (type.Prefix ?? string.Empty) + text + (type.Postfix ?? string.Empty);
    }

    // The stored spelling in the first non-default vernacular ws, or null when the form has none.
    private static string? ScriptMarked(LcmCache cache, IMoForm form)
    {
        var defaultWs = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var others = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle)
            .Where(handle => handle != defaultWs).ToArray();
        if (others.Length == 0) return null;
        var text = others.Select(handle => form.Form.get_String(handle)?.Text).FirstOrDefault(value => !string.IsNullOrEmpty(value));
        if (text is null) return null;
        var type = form.MorphTypeRA;
        return type is null ? text : (type.Prefix ?? string.Empty) + text + (type.Postfix ?? string.Empty);
    }

    private static string Missing(string? id) => id is null ? string.Empty : $"(missing {id[..Math.Min(8, id.Length)]})";
}
