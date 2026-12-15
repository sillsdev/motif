using System.Text.Json.Nodes;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Catalog;

/// <summary>The public Overview view excludes machine time and unpaired parser counters.</summary>
public static class OverviewPresentation
{
    /// <summary>Projects Overview without exposing local durations or unpaired counters.</summary>
    public static JsonObject Overview(OverviewResponse response) => ProjectionJson.ToNode(new
    {
        response.ProjectName, response.MotifStoreCreatedUtc, response.LastFieldWorksSaveUtc,
        response.SelectionWordCount, response.SelectionTextCount, response.SelectionAddedWordCount,
        response.TextOccurrenceCount, response.WordformCount, response.GrammarCounts, response.LexemeCount,
        response.AssessmentId, response.AssessedUtc, response.GrammarFingerprint, response.SelectionFingerprint,
        response.TextCoverage, response.Accuracy,
        Timing = new { response.Timing.ParserWorkLimitedWordCount },
        response.Warnings, response.LastParserRefusal,
        WritingSystems = response.WritingSystems.Select(system => new { system.Id, system.Name, system.Abbreviation, system.Kind,
            system.Position, system.IsDefault }),
        WritingSystemDetail = "The writing-systems read gives the fonts and style sizes of each.",
        LookFirst = new { response.LookFirst.ApprovedLostWords, response.LookFirst.SharedLostMorphemes,
            response.LookFirst.ParserWorkLimitedWords, response.LookFirst.UnknownDifferentWordCount,
            response.LookFirst.ApprovedSameTextDifferentEntryWords, response.LookFirst.ApprovedSameTextDifferentEntryAvailable,
            response.LookFirst.SharedLostMorphemesAvailable, response.LookFirst.UnparsedWords,
            response.LookFirst.StemsWithoutInflectionClass },
        response.FrequencyBands, response.Ambiguity, response.WordOrigins, response.SelectionResolved,
        response.WordCoveragePercent, response.ProjectFileName, response.BaselineCapturedUtc,
        response.BaselineSourceLastWriteUtc, response.IsStale, response.BaselineToken,
    })!.AsObject();
}
