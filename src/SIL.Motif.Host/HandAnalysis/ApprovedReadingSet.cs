using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.HandAnalysis;

/// <summary>One human-approved analysis: its native ids, bundle facts and Reading identity when the bundles verify.</summary>
/// <param name="Signature">Null when the analysis has no morph bundles or a bundle does not verify; never guessed.</param>
/// <param name="Forms">The wordform's text by writing-system id, each in NFD; empty when the fact is built without them.</param>
public sealed record ApprovedAnalysisFact(Guid AnalysisId, Guid WordformId, Guid EvaluationId, Guid AgentId,
    ImmutableArray<BundleFact> Bundles, ReadingSignature? Signature, string? UnsignedCause,
    ImmutableDictionary<string, string>? Forms = null)
{
    /// <summary>The wordform's text in one writing system, in NFD, or null when it has none there.</summary>
    public string? FormIn(string writingSystemId) =>
        Forms is not null && Forms.TryGetValue(writingSystemId, out var form) ? form : null;
}

/// <summary>Why an approved analysis carries no Reading identity.</summary>
public static class ApprovedUnsignedCause
{
    public const string NoMorphBundles = "no-morph-bundles";
    public const string UnverifiedBundle = "unverified-bundle";
}

/// <summary>
/// The human-approved analyses of one project state, matched on the sense-free Reading identity.
/// </summary>
/// <remarks>
/// An analysis is approved when an evaluation by the default user agent or by any other agent flagged human approves it,
/// as <c>AnalysisGuessServices.IsHumanApproved</c> decides, so a project with several analysts reads every analyst's
/// approvals. <c>IWfiWordform.HumanApprovedAnalyses</c> alone would see only the default user agent's. A parser reading
/// cannot choose a sense, so approvals are found by
/// <see cref="ReadingSignature.SenseFree"/> and kept by <see cref="ReadingSignature.ApprovalKept"/>.
/// </remarks>
public sealed class ApprovedReadingSet
{
    private readonly ILookup<string, ApprovedAnalysisFact> _bySenseFree;
    private readonly ILookup<Guid, ApprovedAnalysisFact> _byWordform;
    private readonly ILookup<Guid, ApprovedAnalysisFact> _byAnalysis;

    private ApprovedReadingSet(ImmutableArray<ApprovedAnalysisFact> analyses, int wordforms)
    {
        Analyses = analyses;
        WordformCount = wordforms;
        _byWordform = analyses.ToLookup(fact => fact.WordformId);
        _byAnalysis = analyses.ToLookup(fact => fact.AnalysisId);
        _bySenseFree = analyses.Where(fact => fact.Signature is not null)
            .ToLookup(fact => fact.Signature!.SenseFree().Id, StringComparer.Ordinal);
    }

    /// <summary>Every approved analysis, in analysis-GUID order.</summary>
    public ImmutableArray<ApprovedAnalysisFact> Analyses { get; }

    public int WordformCount { get; }

    public int SignedCount => Analyses.Count(fact => fact.Signature is not null);

    /// <summary>The approved analyses of one wordform, in analysis-GUID order.</summary>
    public ImmutableArray<ApprovedAnalysisFact> ForWordform(Guid wordformId) => [.. _byWordform[wordformId]];

    /// <summary>The approved analysis with this id, if it is approved.</summary>
    public ImmutableArray<ApprovedAnalysisFact> ForAnalysis(Guid analysisId) => [.. _byAnalysis[analysisId]];

    /// <summary>The approved analyses a parser reading still yields.</summary>
    public IReadOnlyList<ApprovedAnalysisFact> KeptBy(ReadingSignature parserReading) =>
        [.. _bySenseFree[parserReading.SenseFree().Id].Where(fact => ReadingSignature.ApprovalKept(fact.Signature!, parserReading))];

    /// <summary>Digest of the approved facts, identifying this state's approvals.</summary>
    public string ContentDigest()
    {
        var text = new StringBuilder();
        foreach (var fact in Analyses)
            text.Append(fact.AnalysisId).Append('|').Append(fact.WordformId).Append('|')
                .Append(fact.Signature?.Id ?? "-").Append('\n');
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Builds a set from facts already read, for callers that hold the facts but not the open project.</summary>
    public static ApprovedReadingSet From(IEnumerable<ApprovedAnalysisFact> analyses)
    {
        ArgumentNullException.ThrowIfNull(analyses);
        var facts = analyses.OrderBy(fact => fact.AnalysisId).ToImmutableArray();
        return new(facts, facts.Select(fact => fact.WordformId).Distinct().Count());
    }

    /// <summary>Reads the approvals from an open project without changing it.</summary>
    public static ApprovedReadingSet Read(LcmCache cache, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var userAgent = cache.LangProject.DefaultUserAgent;
        var facts = ImmutableArray.CreateBuilder<ApprovedAnalysisFact>();
        var wordforms = 0;
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            ct.ThrowIfCancellationRequested();
            wordforms++;
            var forms = Forms(cache, wordform);
            foreach (var analysis in wordform.AnalysesOC)
            {
                var evaluation = HumanApproval(analysis, userAgent);
                if (evaluation is null) continue;
                var signature = ReadingSignatureReader.Read(analysis);
                var cause = signature is not null ? null
                    : analysis.MorphBundlesOS.Count == 0 ? ApprovedUnsignedCause.NoMorphBundles
                    : ApprovedUnsignedCause.UnverifiedBundle;
                facts.Add(new(analysis.Guid, wordform.Guid, evaluation.Guid, evaluation.Owner.Guid,
                    Bundles(analysis), signature, cause, forms));
            }
        }

        return new([.. facts.OrderBy(fact => fact.AnalysisId)], wordforms);
    }

    // The default user agent's own opinion decides when it has one.
    internal static ICmAgentEvaluation? HumanApproval(IWfiAnalysis analysis, ICmAgent userAgent)
    {
        var own = analysis.EvaluationsRC.FirstOrDefault(item => item.Owner == userAgent);
        if (own is not null) return own.Approves ? own : null;
        return analysis.EvaluationsRC.Where(item => item.Approves && item.Owner is ICmAgent { Human: true })
            .OrderBy(item => item.Guid).FirstOrDefault();
    }

    private static ImmutableDictionary<string, string> Forms(LcmCache cache, IWfiWordform wordform)
    {
        var forms = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var ws in wordform.Form.AvailableWritingSystemIds)
            if (wordform.Form.get_String(ws)?.Text is { Length: > 0 } text)
                forms[cache.WritingSystemFactory.GetStrFromWs(ws)] = text.Normalize(NormalizationForm.FormD);
        return forms.ToImmutable();
    }

    private static ImmutableArray<BundleFact> Bundles(IWfiAnalysis analysis) =>
        [.. analysis.MorphBundlesOS.Select(bundle => new BundleFact(bundle.Guid, null, bundle.MorphRA?.Guid,
            bundle.SenseRA?.Guid, bundle.MsaRA?.Guid, bundle.InflTypeRA?.Guid, ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, string>.Empty))];
}
