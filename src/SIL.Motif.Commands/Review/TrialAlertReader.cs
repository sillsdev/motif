using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>The Alerts of a Trial, or why they could not be raised.</summary>
/// <param name="Result">The Alerts and the kind each change raised, or null when <paramref name="Unavailable"/> says why not.</param>
/// <param name="Unavailable">Why the project's opinions could not be read, or null.</param>
internal sealed record AlertRead(ReadingAlertTable.Result? Result, string? Unavailable);

/// <summary>Raises a Trial's Alerts from the project as it stands now, so an approval made after the Trial counts.</summary>
internal static class TrialAlertReader
{
    internal static AlertRead Read(MotifDatabase database, ProjectLocator project, TrialReadingDelta.Measured measured, string jobId)
    {
        var forms = measured.Forms;
        var parsedBefore = measured.Counts.ParsedBefore;
        var changed = forms.Where(form => form.Retired.Count + form.Added.Count + (form.SenseChanges?.Count ?? 0) > 0).ToArray();
        try
        {
            var slop = new ProjectConfigurationReader().Read(project).DoubledSlop;
            var canary = CanaryWords(database, jobId);
            if (changed.Length == 0)
                return new(ReadingAlertTable.Evaluate(forms, parsedBefore, _ => WordOpinions.None, _ => false, slop, canaryWords: canary), null);
            var words = changed.Select(form => form.Word.Normalize(NormalizationForm.FormD)).ToArray();
            var (opinions, dispositions) = ProjectFacts(database, project);
            var marked = ProjectDispositions.MisspelledKeys(dispositions, words);
            var opinionsOf = SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.OpinionsOf(database, opinions, words);
            var answeredWords = OpenAnswerWords(database, jobId);
            var result = ReadingAlertTable.Evaluate(forms, parsedBefore, opinionsOf, marked.Contains, slop,
                answeredWords: answeredWords, canaryWords: canary);
            if (result.Alerts.Summary.FeatureChanges is { Count: > 0 } rawChanges)
                result = WithNamedFeatureChanges(database, project, result, rawChanges);
            return new(result, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, "The project's approvals, spelling marks or configuration could not be read (" + exception.Message + "), so the Alerts are not raised.");
        }
    }

    private static ReadingAlertTable.Result WithNamedFeatureChanges(
        MotifDatabase database,
        ProjectLocator project,
        ReadingAlertTable.Result result,
        IReadOnlyList<FeatureChangeGroup> rawChanges)
    {
        try
        {
            IReadOnlyList<FeatureChangeGroup> named;
            if (TrialProjectRead.Current is { } shared)
                named = shared.ReadSaved(database, project, cache => ResolveNames(cache, rawChanges));
            else
            {
                using var reader = SavedProjectReader.Open(database, project, CancellationToken.None);
                named = ResolveNames(reader.Cache, rawChanges);
            }
            return result with
            {
                Alerts = result.Alerts with
                {
                    Summary = result.Alerts.Summary with { FeatureChanges = named },
                },
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Display-name lookup must never suppress the Alerts themselves.
            return result;
        }
    }

    private static IReadOnlyList<FeatureChangeGroup> ResolveNames(
        SIL.LCModel.LcmCache cache,
        IReadOnlyList<FeatureChangeGroup> rawChanges)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var morphemeCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var featureCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var valueCache = new Dictionary<string, string>(StringComparer.Ordinal);

        string BestText(SIL.LCModel.IMultiAccessorBase? multi)
        {
            if (multi is null) return "";
            var best = multi.BestAnalysisAlternative?.Text;
            if (!string.IsNullOrWhiteSpace(best) && best != "***") return best;
            for (var i = 0; i < multi.StringCount; i++)
            {
                var candidate = multi.GetStringFromIndex(i, out _).Text;
                if (!string.IsNullOrWhiteSpace(candidate) && candidate != "***") return candidate;
            }
            return "";
        }

        string BestVernText(SIL.LCModel.IMultiAccessorBase? multi)
        {
            if (multi is null) return "";
            var best = multi.BestVernacularAlternative?.Text;
            if (!string.IsNullOrWhiteSpace(best) && best != "***") return best;
            return BestText(multi);
        }

        string MorphemeName(string id)
        {
            if (morphemeCache.TryGetValue(id, out var cached)) return cached;
            var name = id;
            if (CanonicalId.TryParse(id, out var cid) && repository.TryGetObject(cid.ToGuid(), out var obj))
            {
                if (obj is SIL.LCModel.ILexEntry entry)
                {
                    var form = BestVernText(entry.LexemeFormOA?.Form);
                    if (string.IsNullOrEmpty(form)) form = entry.HeadWord?.Text ?? "";
                    var gloss = entry.SensesOS.Count > 0 ? BestText(entry.SensesOS[0].Gloss) : "";
                    if (!string.IsNullOrEmpty(form))
                        name = string.IsNullOrEmpty(gloss) ? form : $"{form} ({gloss})";
                }
                else if (obj is SIL.LCModel.IMoForm moForm)
                {
                    var form = BestVernText(moForm.Form);
                    if (!string.IsNullOrEmpty(form)) name = form;
                }
            }
            return morphemeCache[id] = name;
        }

        string FeatureSegmentName(string id)
        {
            if (CanonicalId.TryParse(id, out var cid) && repository.TryGetObject(cid.ToGuid(), out var obj) &&
                obj is SIL.LCModel.IFsFeatDefn feat)
            {
                var name = BestText(feat.Name);
                if (!string.IsNullOrEmpty(name)) return name;
                var abbrev = BestText(feat.Abbreviation);
                if (!string.IsNullOrEmpty(abbrev)) return abbrev;
            }
            return id;
        }

        string FeaturePathName(string path)
        {
            if (featureCache.TryGetValue(path, out var cached)) return cached;
            var (prefix, raw) = ReadingAlertTable.SplitFeatureRole(path);
            var named = prefix + string.Join(".", raw.Split('/').Select(FeatureSegmentName));
            return featureCache[path] = named;
        }

        string ValueName(string id)
        {
            if (valueCache.TryGetValue(id, out var cached)) return cached;
            var name = id;
            if (CanonicalId.TryParse(id, out var cid) && repository.TryGetObject(cid.ToGuid(), out var obj) &&
                obj is SIL.LCModel.IFsSymFeatVal value)
            {
                var text = BestText(value.Name);
                if (string.IsNullOrEmpty(text)) text = BestText(value.Abbreviation);
                if (!string.IsNullOrEmpty(text)) name = text;
            }
            return valueCache[id] = name;
        }

        return ReadingAlertTable.NameFeatureChanges(rawChanges, MorphemeName, FeaturePathName, ValueName);
    }

    private static (AnalysisOpinionSet Opinions, IReadOnlyDictionary<string, ProjectDisposition> Dispositions) ProjectFacts(
        MotifDatabase database, ProjectLocator project)
    {
        if (TrialProjectRead.Current is { } shared)
            return (shared.Opinions(database, project), shared.Dispositions(database, project));
        using var reader = SavedProjectReader.Open(database, project, CancellationToken.None);
        return (AnalysisOpinionSet.Read(reader.Cache), ProjectDispositions.Read(reader.Cache));
    }

    // The words the Trial measured only as its canary, in NFD; none for a Trial that froze no canary.
    private static IReadOnlySet<string> CanaryWords(MotifDatabase database, string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        var list = job is null ? null : TrialJobInput.Parse(job.InputJson).CanaryList;
        return list is null ? new HashSet<string>() : JobWordLists.Read(database, list)
            .Select(word => word.Normalize(NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// What people and the assistant have said about each word, from the project as it stands now plus the Answers stored for words it does not hold.
    /// The Alerts and the pattern cover read opinions here, so the gate and a <see cref="ReadingAlertKinds.DisapprovedGained"/> Alert cannot disagree.
    /// </summary>
    internal static Func<string, WordOpinions> OpinionsOf(MotifDatabase database, ProjectLocator project, IReadOnlyCollection<string> wordsNfd)
    {
        AnalysisOpinionSet opinions;
        if (TrialProjectRead.Current is { } shared) opinions = shared.Opinions(database, project);
        else
        {
            using var reader = SavedProjectReader.Open(database, project, CancellationToken.None);
            opinions = AnalysisOpinionSet.Read(reader.Cache);
        }
        return SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.OpinionsOf(database, opinions, wordsNfd);
    }

    // The words the Trial's Proposal now holds an Answer about, however recorded since the Trial.
    private static IReadOnlySet<string> OpenAnswerWords(MotifDatabase database, string jobId)
    {
        try
        {
            var job = new JobRepository(database).Get(jobId);
            if (job is null || ProposalRevisionReference.ProposalIdOf(job.InputJson) is not { } named)
                return new HashSet<string>();
            var id = CanonicalId.Parse(named);
            var repository = new ProposalRepository(database);
            var record = repository.Get(id);
            var envelope = record.DraftName is not null
                ? ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(ProposalCommands.DeserializeDraft(record.ProposalJson!)))
                : repository.GetFinalized(id).Envelope;
            return AnswerOperations.Records(envelope).Select(answer => answer.Word.Normalize(NormalizationForm.FormD))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A Trial whose Proposal cannot be read has no open Answers to count.
            return new HashSet<string>();
        }
    }
}
