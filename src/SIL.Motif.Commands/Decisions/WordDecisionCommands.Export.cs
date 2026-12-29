using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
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
        return ProjectStoreCommand.ReadExisting(request.FwDataPath, absent, (database, _) =>
        {
            var lines = new List<string>();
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
                    lines.Add(WordDecisionFile.Write(kind, row.Form, By(row.RecordedBy), Time(row.RecordedUtc), null,
                        row.Intended, row.Evidence));
                }
                offset += page.Count;
                if (page.Count == 0 || offset >= total) break;
            }

            var opinions = new CorpusWordOpinionRepository(database);
            foreach (var (row, recorded) in opinions.AllStanding())
            {
                var morphemes = JsonSerializer.Deserialize<ReadingSignature>(row.Signature)!.Morphemes;
                var reading = morphemes.All(morpheme => morpheme.AllomorphId is not null || morpheme.MsaId is not null)
                    ? morphemes.Select(morpheme => new WordDecisionFile.Morph(morpheme.AllomorphId, morpheme.MsaId,
                        morpheme.InflectionTypeId)).ToArray()
                    : null;
                if (reading is null) unread++;
                lines.Add(WordDecisionFile.Write(MotifTags.SlugOf(row.Decision == "approve"
                        ? MotifTagKind.RightReading : MotifTagKind.WrongReading),
                    row.Form, By(row.Agent), Time(recorded), reading, null, row.Rationale));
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
            var text = lines.Count == 0 ? "" : string.Join('\n', lines) + "\n";
            var (receipt, refusal) = OutFileGuard.WriteText(request.FilePath, request.Force, text, lines.Count,
                request.FwDataPath, actor);
            return refusal is not null
                ? CommandOutcome<ExportWordDecisionsResponse>.Refused(refusal)
                : CommandOutcome<ExportWordDecisionsResponse>.Success(
                    new(receipt! with { Format = "jsonl" }, people, agents, others, notices));
        });
    }

    private static string Time(string recordedUtc) => DecisionStanding.Time(
        DateTimeOffset.Parse(recordedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
}
