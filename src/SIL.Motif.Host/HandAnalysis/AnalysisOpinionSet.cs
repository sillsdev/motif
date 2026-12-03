using System.Collections.Immutable;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Host.HandAnalysis;

/// <summary>What people and the Motif assistant have said about one wordform's analyses and spelling.</summary>
/// <param name="HumanApproved">The Readings of analyses a person approves.</param>
/// <param name="HumanDisapproved">The Readings of analyses a person disapproves.</param>
/// <param name="AssistantApproved">The Readings of analyses the Motif assistant approves.</param>
/// <param name="AssistantDisapproved">The Readings of analyses the Motif assistant disapproves.</param>
/// <param name="SpellingIncorrect">Whether FieldWorks marks the wordform's spelling incorrect.</param>
public sealed record WordOpinions(ImmutableArray<ReadingSignature> HumanApproved, ImmutableArray<ReadingSignature> HumanDisapproved,
    ImmutableArray<ReadingSignature> AssistantApproved, ImmutableArray<ReadingSignature> AssistantDisapproved, bool SpellingIncorrect)
{
    /// <summary>A word nobody has said anything about.</summary>
    public static readonly WordOpinions None = new([], [], [], [], false);
}

/// <summary>The opinions of one project state, by wordform text in NFD, read without changing the project.</summary>
public sealed class AnalysisOpinionSet
{
    private const int IncorrectSpellingStatus = 2;
    private readonly Dictionary<string, WordOpinions> _byWord;

    private AnalysisOpinionSet(Dictionary<string, WordOpinions> byWord) => _byWord = byWord;

    /// <summary>How many wordforms carry an opinion or a spelling mark.</summary>
    public int Count => _byWord.Count;

    /// <summary>The opinions about a word in any form of it; <paramref name="wordNfd"/> must be in NFD.</summary>
    public WordOpinions For(string wordNfd) => _byWord.GetValueOrDefault(wordNfd, WordOpinions.None);

    /// <summary>Reads every wordform's opinions from an open project.</summary>
    public static AnalysisOpinionSet Read(LcmCache cache, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var userAgent = cache.LangProject.DefaultUserAgent;
        var assistant = MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version);
        var result = new Dictionary<string, WordOpinions>(StringComparer.Ordinal);
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            ct.ThrowIfCancellationRequested();
            var humanApproved = ImmutableArray.CreateBuilder<ReadingSignature>();
            var humanDisapproved = ImmutableArray.CreateBuilder<ReadingSignature>();
            var assistantApproved = ImmutableArray.CreateBuilder<ReadingSignature>();
            var assistantDisapproved = ImmutableArray.CreateBuilder<ReadingSignature>();
            foreach (var analysis in wordform.AnalysesOC)
            {
                if (analysis.EvaluationsRC.Count == 0 || ReadingSignatureReader.Read(analysis) is not { } signature) continue;
                switch (HumanOpinion(analysis, userAgent))
                {
                    case true: humanApproved.Add(signature); break;
                    case false: humanDisapproved.Add(signature); break;
                }
                var assistantEvaluation = analysis.EvaluationsRC.FirstOrDefault(item => item.Owner.Guid == assistant);
                if (assistantEvaluation is not null) (assistantEvaluation.Approves ? assistantApproved : assistantDisapproved).Add(signature);
            }
            var incorrect = wordform.SpellingStatus == IncorrectSpellingStatus;
            if (humanApproved.Count + humanDisapproved.Count + assistantApproved.Count + assistantDisapproved.Count == 0 && !incorrect) continue;
            var opinions = new WordOpinions(humanApproved.ToImmutable(), humanDisapproved.ToImmutable(),
                assistantApproved.ToImmutable(), assistantDisapproved.ToImmutable(), incorrect);
            foreach (var ws in wordform.Form.AvailableWritingSystemIds)
                if (wordform.Form.get_String(ws)?.Text is { Length: > 0 } text)
                    result[text.Normalize(NormalizationForm.FormD)] = Merge(result.GetValueOrDefault(text.Normalize(NormalizationForm.FormD)), opinions);
        }
        return new(result);
    }

    // True when a person approves the analysis, false when one disapproves it, null with no opinion.
    private static bool? HumanOpinion(IWfiAnalysis analysis, ICmAgent userAgent)
    {
        if (analysis.EvaluationsRC.FirstOrDefault(item => item.Owner == userAgent) is { } own) return own.Approves;
        if (ApprovedReadingSet.HumanApproval(analysis, userAgent) is not null) return true;
        return analysis.EvaluationsRC.Any(item => !item.Approves && item.Owner is ICmAgent { Human: true }) ? false : null;
    }

    private static WordOpinions Merge(WordOpinions? first, WordOpinions second) => first is null ? second : new(
        first.HumanApproved.AddRange(second.HumanApproved), first.HumanDisapproved.AddRange(second.HumanDisapproved),
        first.AssistantApproved.AddRange(second.AssistantApproved), first.AssistantDisapproved.AddRange(second.AssistantDisapproved),
        first.SpellingIncorrect || second.SpellingIncorrect);
}
