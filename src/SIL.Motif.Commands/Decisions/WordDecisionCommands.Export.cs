using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Decisions;

public static partial class WordDecisionCommands
{
    /// <summary>Writes the store's standing dispositions and word opinions as a decisions file, for review.</summary>
    public static CommandOutcome<ExportWordDecisionsResponse> Export(ExportWordDecisionsRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.From != "store")
            return CommandOutcome<ExportWordDecisionsResponse>.Refused(new Refusal(RefusalCodes.WordDecisionSourceUnknown,
                FailureReason.InvalidArgument, "--from takes \"store\"."));
        var absent = CommandOutcome<ExportWordDecisionsResponse>.Refused(new Refusal(RefusalCodes.WordDecisionNoStore,
            FailureReason.NotFound, "This project has no Motif store yet, so it holds no decisions."));
        return ProjectStoreCommand.ReadExisting(request.FwDataPath, absent, (database, project) =>
        {
            var found = new List<Exported>();
            var (people, agents, named, others, unread) = (0, 0, 0, 0, 0);
            string By(string recorded)
            {
                if (recorded == CorpusWordOpinionAgents.Person)
                {
                    people++;
                    return WordDecisionFile.Person;
                }
                // A recorded name is never written: the file may be published, and it can be a computer's user name.
                if (recorded is not (CorpusWordOpinionAgents.Assistant or AnswerAuthors.Assistant)) named++;
                agents++;
                return WordDecisionFile.Agent;
            }

            var dispositions = new WordTypeDispositionRepository(database);
            for (var offset = 0; ;)
            {
                var (page, total) = dispositions.List(null, offset, 500);
                foreach (var row in page)
                {
                    var kind = row.Category switch
                    {
                        "other-language" => MotifTags.SlugOf(MotifTagKind.ForeignWord),
                        "misspelling" => MotifTags.SlugOf(MotifTagKind.Misspelled),
                        var same => same,
                    };
                    if (kind is "name" or "loan") others++;
                    found.Add(new(kind, row.Form, By(row.RecordedBy), Time(row.RecordedUtc), null, row.Intended,
                        row.Evidence, kind is not ("name" or "loan")));
                }
                offset += page.Count;
                if (page.Count == 0 || offset >= total) break;
            }

            // Approvals and sentences are read from one load of one saved state.
            using var saved = new SavedProjectRead(project);
            var opinions = new CorpusWordOpinionRepository(database);
            var standing = opinions.AllStanding().ToArray();
            var onlyReading = OnlyReadings(database, project, saved, standing.Select(item => item.Opinion).ToArray());
            foreach (var (row, recorded) in standing)
            {
                var morphemes = JsonSerializer.Deserialize<ReadingSignature>(row.Signature)!.Morphemes;
                var reading = morphemes.All(morpheme => morpheme.AllomorphId is not null || morpheme.MsaId is not null)
                    ? morphemes.Select(morpheme => new WordDecisionFile.Morph(morpheme.AllomorphId, morpheme.MsaId,
                        morpheme.InflectionTypeId)).ToArray()
                    : null;
                if (reading is null) unread++;
                found.Add(new(MotifTags.SlugOf(row.Decision == "approve"
                        ? MotifTagKind.RightReading : MotifTagKind.WrongReading),
                    row.Form, By(row.Agent), Time(recorded), reading, null, row.Rationale,
                    reading is not null && onlyReading.Contains(DecisionStanding.Clean(row.Form))));
            }

            var unreadSources = new List<string>();
            var picked = Picked(project, saved, found.Where(row => row.Sure).Select(row => row.Word).ToArray(), unreadSources);
            var lines = new List<string>();
            var without = 0;
            foreach (var row in found)
            {
                var sentence = row.Sure ? picked.GetValueOrDefault(DecisionStanding.Clean(row.Word)) : null;
                if (sentence is null && row.Kind is not ("name" or "loan")) without++;
                lines.Add(WordDecisionFile.Write(row.Kind, row.Word, row.By, row.When, row.Reading, row.Intended,
                    row.Reason, sentence));
            }

            var ended = dispositions.EndedCount() + opinions.EndedCount();
            var notices = new List<string>();
            if (named > 0)
                notices.Add($"{named} rows were recorded under a name; Motif cannot tell whether a person made them, so " +
                    "they are exported as an agent's.");
            if (ended > 0) notices.Add($"{ended} ended rows no longer stand and are not written.");
            if (unread > 0)
                notices.Add($"{unread} readings name a morpheme the project did not hold, so their rows have no reading " +
                    "and an import refuses them.");
            if (without > 0) notices.Add($"no sentence: {without}");
            if (unreadSources.Count > 0)
                notices.Add($"Sentences were not read from the Sources {string.Join(", ", unreadSources.Take(20))}.");
            var text = lines.Count == 0 ? "" : string.Join('\n', lines) + "\n";
            var (receipt, refusal) = OutFileGuard.WriteText(request.FilePath, request.Force, text, lines.Count,
                request.FwDataPath, actor);
            return refusal is not null
                ? CommandOutcome<ExportWordDecisionsResponse>.Refused(refusal)
                : CommandOutcome<ExportWordDecisionsResponse>.Success(
                    new(receipt! with { Format = "jsonl" }, people, agents, others, notices));
        });
    }

    // Sure means no sentence holding the word can show another reading than the row's.
    private sealed record Exported(string Kind, string Word, string By, string When,
        IReadOnlyList<WordDecisionFile.Morph>? Reading, string? Intended, string? Reason, bool Sure);

    // The words whose one decided reading is also the only one the stored parse gives and a person approved.
    private static IReadOnlySet<string> OnlyReadings(MotifDatabase database, ProjectLocator project,
        SavedProjectRead saved, IReadOnlyList<CorpusWordOpinion> opinions)
    {
        var only = new HashSet<string>(StringComparer.Ordinal);
        if (opinions.Count == 0) return only;
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeResolvedReadings: false,
            includeWordContext: false);
        if (!evidence.Succeeded) return only;
        var parsed = evidence.Value!.EffectiveWords
            .Where(word => word.Morphology is { Capped: false, TimedOut: false, Analyses.Count: 1 })
            .GroupBy(word => DecisionStanding.Clean(word.Word), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Morphology!.Analyses[0], StringComparer.Ordinal);
        static string? Id(string? id) => WordDecisionFile.Guid(id, out var guid) ? guid : id;
        foreach (var word in opinions.GroupBy(row => DecisionStanding.Clean(row.Form), StringComparer.Ordinal))
        {
            var signatures = word.Select(row => row.Signature).Distinct(StringComparer.Ordinal).ToArray();
            if (signatures.Length != 1 || !parsed.TryGetValue(word.Key, out var parse)) continue;
            var decided = JsonSerializer.Deserialize<ReadingSignature>(signatures[0])!.Morphemes;
            if (parse.Morphs.All(morph => morph.GuessedString is null) &&
                parse.Morphs.Select(morph => (Id(morph.Form), Id(morph.Msa), Id(morph.InflType)))
                    .SequenceEqual(decided.Select(morpheme =>
                        (Id(morpheme.AllomorphId), Id(morpheme.MsaId), Id(morpheme.InflectionTypeId)))))
                only.Add(word.Key);
        }
        if (only.Count == 0) return only;
        return saved.Read((_, cache) =>
        {
            only.RemoveWhere(word => ApprovedOtherwise(cache, word, parsed[word]));
            return only;
        });
    }

    private static bool ApprovedOtherwise(LcmCache cache, string word, ParseAnalysis reading)
    {
        var form = TsStringUtils.MakeString(word, cache.DefaultVernWs);
        if (!cache.ServiceLocator.GetInstance<IWfiWordformRepository>().TryGetObject(form, out var wordform))
            return false;
        var people = cache.LangProject.AnalyzingAgentsOC.Where(agent => agent.Human)
            .Append(cache.LangProject.DefaultUserAgent).ToArray();
        return wordform.AnalysesOC.Any(analysis => !AnalysisChangeComposer.Matches(analysis, reading) &&
            people.Any(agent => analysis.GetAgentOpinion(agent) == Opinions.approves));
    }

    private static IReadOnlyDictionary<string, SourceSentence> Picked(ProjectLocator project,
        SavedProjectRead saved, IReadOnlyList<string> words, List<string> unread)
    {
        if (words.Count == 0) return new Dictionary<string, SourceSentence>();
        return saved.Read((_, cache) => SentencePicker.Pick(words,
            SourceSentences.Read(project, SourceList.Read(cache), unread), SourceApprovals.Tokeniser(cache)));
    }

    private static string Time(string recordedUtc) => DecisionStanding.Time(
        DateTimeOffset.Parse(recordedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
}
