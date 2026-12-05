namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An analyses request named a word that is empty or blank.</summary>
    public const string AnalysesEmptyWord = "analyses.empty-word";

    /// <summary>An Answer to a change that overturns a person's decision gave no rationale.</summary>
    public const string AnalysisDecisionRationaleRequired = "analysis-decision.rationale-required";

    /// <summary>An Answer named a change or group that the Proposal's newest Trial does not hold.</summary>
    public const string AnalysisDecisionChangeNotInTrial = "analysis-decision.change-not-in-trial";

    /// <summary>The Motif assistant asked to endorse; only a person endorses.</summary>
    public const string AnalysisDecisionEndorsePersonOnly = "analysis-decision.endorse-person-only";

    /// <summary>An agent's compose call would write the default user's evaluation or a Source occurrence approval; approving words is a person's action.</summary>
    public const string ComposeApprovePersonOnly = "compose.approve-person-only";

    /// <summary>An agent's compose call would set or clear a wordform's FieldWorks spelling status; marking a spelling is a person's action.</summary>
    public const string ComposeSpellingPersonOnly = "compose.spelling-person-only";

    /// <summary>An Endorse named a change on which the assistant holds no opinion.</summary>
    public const string AnalysisDecisionNothingToEndorse = "analysis-decision.nothing-to-endorse";
}
