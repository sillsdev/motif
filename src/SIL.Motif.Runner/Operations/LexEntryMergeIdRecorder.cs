using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Records which objects an entry merge absorbed into which survivor objects, as LibLCM's own merge repointed them.
/// Before the merge, one throwaway morph bundle references each sense and form of the merged entry; LibLCM's merge
/// repoints a reference to an absorbed sense or form at the object that absorbed it, so the bundle names the survivor
/// object afterwards. An MSA is replaced on its senses by LibLCM's <c>EqualsMsa</c> match rather than by repointing, so
/// each MSA is paired before the merge with the survivor's one equal MSA and recorded when the merge deleted it. An object
/// whose survivor cannot be named is not recorded. The bundles are deleted before the merge step ends.
/// </summary>
internal sealed class LexEntryMergeIdRecorder
{
    private const string MarkerForm = "\u0001motif-entry-merge-marker";
    private readonly IWfiWordform _markers;
    private readonly List<(string Kind, string Retired, IWfiMorphBundle Bundle)> _bundles = [];
    private readonly List<(string Retired, IMoMorphSynAnalysis Msa, IMoMorphSynAnalysis[] Matches)> _msas = [];

    private LexEntryMergeIdRecorder(IWfiWordform markers) => _markers = markers;

    /// <summary>Marks every owned sense, MSA and form of <paramref name="merged"/>.</summary>
    internal static LexEntryMergeIdRecorder Begin(LcmCache cache, ILexEntry merged, ILexEntry survivor)
    {
        var services = cache.ServiceLocator;
        var wordform = services.GetInstance<IWfiWordformFactory>()
            .Create(TsStringUtils.MakeString(MarkerForm, cache.DefaultVernWs));
        var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
        wordform.AnalysesOC.Add(analysis);
        var recorder = new LexEntryMergeIdRecorder(wordform);
        IWfiMorphBundle Bundle()
        {
            var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            return bundle;
        }
        foreach (var sense in merged.AllSenses.ToArray())
        {
            var bundle = Bundle();
            bundle.SenseRA = sense;
            recorder._bundles.Add(("senses", Id(sense.Guid), bundle));
        }
        foreach (var msa in merged.MorphoSyntaxAnalysesOC.ToArray())
            recorder._msas.Add((Id(msa.Guid), msa, [.. survivor.MorphoSyntaxAnalysesOC
                .Where(other => other.ClassID == msa.ClassID && other.EqualsMsa(msa))]));
        var forms = merged.AlternateFormsOS.Cast<IMoForm>().Concat(merged.LexemeFormOA is { } lexeme ? [lexeme] : []).ToArray();
        foreach (var form in forms)
        {
            var bundle = Bundle();
            bundle.MorphRA = form;
            recorder._bundles.Add(("allomorphs", Id(form.Guid), bundle));
        }
        return recorder;
    }

    /// <summary>
    /// Reads where each marked object went and removes the markers. Only an object that no longer exists is recorded, with
    /// the survivor object that replaced it; an object that moved keeps its id and needs no entry.
    /// </summary>
    internal JsonElement Finish(CanonicalId retiredEntry, CanonicalId survivorEntry)
    {
        var absorbed = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal)
            { ["senses"] = new(StringComparer.Ordinal), ["msas"] = new(StringComparer.Ordinal), ["allomorphs"] = new(StringComparer.Ordinal) };
        foreach (var (kind, retired, bundle) in _bundles)
        {
            ICmObject? now = kind == "senses" ? bundle.SenseRA : bundle.MorphRA;
            if (now is { IsValidObject: true } && Id(now.Guid) != retired) absorbed[kind][retired] = Id(now.Guid);
        }
        foreach (var (retired, msa, matches) in _msas)
            if (!msa.IsValidObject && matches.Length == 1 && matches[0].IsValidObject) absorbed["msas"][retired] = Id(matches[0].Guid);
        _markers.Delete();
        return JsonSerializer.SerializeToElement(new
        {
            entry = retiredEntry.Value,
            into = survivorEntry.Value,
            senses = absorbed["senses"],
            msas = absorbed["msas"],
            allomorphs = absorbed["allomorphs"],
        });
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
}
