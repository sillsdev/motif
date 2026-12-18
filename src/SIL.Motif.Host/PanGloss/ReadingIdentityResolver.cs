using SIL.LCModel;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Reads the canonical Reading identity of parser readings against one grammar's project file, with the same
/// <see cref="ReadingSignatureReader"/> the Trial freezes its readings with, so a diff of two grammars and a Trial agree
/// on what a changed reading is (ids, inflection-feature values, senses and derivation all count).
/// </summary>
public sealed class ReadingIdentityResolver : IDisposable
{
    private readonly BaselineReadCache _project;
    private readonly ReadingSignatureReader _reader;
    private readonly object _gate = new();

    private ReadingIdentityResolver(BaselineReadCache project)
    {
        _project = project;
        _reader = new ReadingSignatureReader(project.Cache);
    }

    /// <summary>Opens a private read copy of the project file; the caller disposes the resolver.</summary>
    public static ReadingIdentityResolver Open(string fwDataPath) => new(BaselineReadCache.Open(fwDataPath));

    /// <summary>The identity of one reading made of these morphs, as the Trial's signature digest.</summary>
    /// <param name="morphs">The reading's form id, analysis id and inflection type id, in surface order.</param>
    /// <param name="withoutAllomorphs">Whether each morph is named by its entry and MSA, not by its allomorph id.</param>
    public string Identity(IEnumerable<(string Form, string Msa, string? InflType)> morphs, bool withoutAllomorphs = false) =>
        (withoutAllomorphs ? new ReadingSignature([.. Signature(morphs).Morphemes.Select(morpheme => morpheme with { AllomorphId = null })]) : Signature(morphs)).Id;

    /// <summary>The canonical id of the entry that owns an allomorph of this project; null when the id is not an allomorph of it.</summary>
    public string? EntryOf(string form)
    {
        lock (_gate)
            return Guid.TryParse(form, out var guid) && _project.Cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var found) &&
                found is IMoForm { Owner: ILexEntry entry } ? SIL.Motif.Contract.Ids.CanonicalId.FromGuid(entry.Guid).Value : null;
    }

    /// <summary>The canonical signature of one reading made of these morphs, which names its entry, analyses, allomorphs and features.</summary>
    public ReadingSignature Signature(IEnumerable<(string Form, string Msa, string? InflType)> morphs)
    {
        var analysis = new ParseAnalysis([.. morphs.Select(morph => new ParseMorph(morph.Form, morph.Msa, morph.InflType, null))]);
        lock (_gate) return _reader.Capture(analysis).Signature!;
    }

    /// <summary>Resolves one morph's canonical identity payload against this project.</summary>
    public ReadingMorpheme ResolveMorph(string form, string msa, string? inflType)
    {
        lock (_gate) return _reader.ResolveMorph(form, msa, inflType);
    }

    public void Dispose() => _project.Dispose();
}
