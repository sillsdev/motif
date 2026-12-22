using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads the newest stored parser timing rate for the setup estimate.</summary>
public static class SelectionLimitEstimateQuery
{
    /// <summary>Returns the latest Coverage rate, or the typical-machine fallback without usable statistics.</summary>
    public static CommandOutcome<ParserAttemptRate> ReadParserAttemptRate(string projectPath) =>
        ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<ParserAttemptRate>.Success(ParserWorkLimitEstimator.TypicalMachineRate),
            (database, _) =>
            CommandOutcome<ParserAttemptRate>.Success(ParseRunLimits.ReadRate(new AssessmentRepository(database))));
}
