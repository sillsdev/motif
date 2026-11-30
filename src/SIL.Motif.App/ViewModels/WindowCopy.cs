namespace SIL.Motif.App.ViewModels;

/// <summary>Copy shared by the App's window presenters and views.</summary>
public static class WindowCopy
{
    /// <summary>The prompt shown when the current Baseline has no matching Assessment.</summary>
    public static string NothingParsedSinceRefresh => MotifAppStrings.WindowNothingParsedSinceRefresh;

    /// <summary>The prompt shown while an Assessment is active.</summary>
    public static string ParsingSeeTopRow => MotifAppStrings.WindowParsingSeeTopRow;

    /// <summary>The disabled reason when no word list is selected.</summary>
    public static string ChooseAWordListFirst => MotifAppStrings.WindowChooseAWordListFirst;

    /// <summary>The disabled reason when an empty list cannot provide words to tick.</summary>
    public static string NoWordsInListToTick => MotifAppStrings.WindowNoWordsInListToTick;

    /// <summary>The disabled reason when no words have been ticked.</summary>
    public static string TickWordsFirst => MotifAppStrings.WindowTickWordsFirst;

    /// <summary>The freshness note shown beside a Try a Word result made against an older save.</summary>
    public static string FieldWorksSavedSince => MotifAppStrings.WindowFieldWorksSavedSince;
}
