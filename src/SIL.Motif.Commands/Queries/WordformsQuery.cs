using SIL.Motif.Host.Texts;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Runs a query over the wordforms source: each WfiWordform of the Baseline with its current SpellingStatus, read from the
/// project itself, so a mark made in FieldWorks counts. Where Motif staged the mark, its evidence gives the standard form and note.
/// </summary>
internal static class WordformsQuery
{
    public static CommandOutcome<FormsQueryResponse> Run(FormsQueryRequest request)
    {
        var query = request.Query;
        if (query.At is not null && query.At.Trim() != QuerySideNames.Baseline)
            return Refuse(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                "The wordforms source reads the Baseline; use --at baseline or leave --at out.");
        if (query.Vs is not null || query.Sort is not null || query.Change is not null || query.Evidence ||
            query.Score is { Count: > 0 } || query.Members is { Count: > 0 } || query.Unit is not null)
            return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                "The wordforms source takes selectors, --group, --limit and --examples only.");
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            Refuse(RefusalCodes.QueryStateUnavailable, FailureReason.Refused, "The project has no Motif store, so there is no Baseline to read."),
            (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return Refuse(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                    BaselineAdvice.Missing("The project has no current Baseline.", project.FullFwDataPath));
            try
            {
                var evidence = Evidence(database);
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                var rows = Read(reader.Cache, evidence);
                var result = FormQuery.RunRows(query, rows, []);
                return CommandOutcome<FormsQueryResponse>.Success(new FormsQueryResponse("", "", "", false, 0, result) { Source = QuerySources.Wordforms });
            }
            catch (QueryTooManyGroupsException error)
            {
                return Refuse(RefusalCodes.QueryTooManyGroups, FailureReason.InvalidArgument, error.Message);
            }
            catch (ArgumentException error)
            {
                return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, error.Message);
            }
        });
    }

    // The latest applied spelling-status mark of each wordform: its standard form and note.
    private static Dictionary<string, (string Intended, string Note)> Evidence(MotifDatabase database)
    {
        var latest = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        var saved = SavedOrder(database);
        // Oldest saved Proposal first; the stable sort keeps operations in order.
        foreach (var row in ProposalCommands.ReadEvidenceRows(database, out _)
                     .OrderBy(row => saved.GetValueOrDefault(row.ProposalId, ""), StringComparer.Ordinal))
        {
            if (row.Kind == WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus) { latest.Remove(row.Subject); continue; }
            if (row.Kind != WfiWordformSpellingStatusOperationKinds.SetSpellingStatus) continue;
            row.Detail.TryGetValue("intendedForm", out var intended);
            if (intended is null) row.Detail.TryGetValue("standardForm", out intended);
            row.Detail.TryGetValue("note", out var note);
            latest[row.Subject] = (intended ?? "", note ?? "");
        }
        return latest;
    }

    private static Dictionary<string, string> SavedOrder(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, MAX(CreatedUtc) FROM ProposalRevisions GROUP BY ProposalId;";
        using var reader = command.ExecuteReader();
        var order = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) order[reader.GetString(0)] = reader.GetString(1);
        return order;
    }

    private static List<QueryRow> Read(LcmCache cache, Dictionary<string, (string Intended, string Note)> evidence)
    {
        var occurrences = new Dictionary<Guid, int>();
        foreach (var segment in cache.ServiceLocator.GetInstance<ISegmentRepository>().AllInstances().Where(CountedTexts.Counts))
            foreach (var analysis in segment.AnalysesRS)
                if (analysis.Wordform is { } wordform)
                    occurrences[wordform.Guid] = occurrences.GetValueOrDefault(wordform.Guid) + 1;
        var rows = new List<QueryRow>();
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().OrderBy(word => word.Guid))
        {
            var form = wordform.Form.get_String(cache.DefaultVernWs)?.Text;
            if (string.IsNullOrEmpty(form)) continue;
            var id = CanonicalId.FromGuid(wordform.Guid).Value;
            var status = (SpellingStatusStates)wordform.SpellingStatus switch
            {
                SpellingStatusStates.correct => nameof(SpellingStatusStates.correct),
                SpellingStatusStates.incorrect => nameof(SpellingStatusStates.incorrect),
                _ => nameof(SpellingStatusStates.undecided),
            };
            var (intended, note) = status == nameof(SpellingStatusStates.incorrect) && evidence.TryGetValue(id, out var found) ? found : ("", "");
            rows.Add(new QueryRow(id, [[form], [status], intended.Length == 0 ? [] : [intended], note.Length == 0 ? [] : [note],
                [occurrences.GetValueOrDefault(wordform.Guid).ToString(System.Globalization.CultureInfo.InvariantCulture)]]));
        }
        return rows;
    }

    private static CommandOutcome<FormsQueryResponse> Refuse(string code, FailureReason reason, string message) =>
        CommandOutcome<FormsQueryResponse>.Refused(new Refusal(code, reason, message));
}
