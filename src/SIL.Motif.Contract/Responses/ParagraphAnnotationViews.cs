namespace SIL.Motif.Contract.Responses;

/// <summary>Names of the effects that list what a change of a paragraph's text does to a person's work on its words.</summary>
public static class ParagraphAnnotationViews
{
    /// <summary>Word choices lost in kept segments; changes are keyed by segment id and hold the words.</summary>
    public const string LostWordChoices = "analysis/stTxtPara/lostWordChoices";

    /// <summary>Removed text tags; changes are keyed by tag id and hold the words.</summary>
    public const string RemovedTextTags = "analysis/stTxtPara/removedTextTags";

    /// <summary>Removed chart cells and emptied rows; changes are keyed by id and hold the words.</summary>
    public const string RemovedChartCells = "analysis/stTxtPara/removedChartCells";

    /// <summary>Kept text tags that now stand on other words.</summary>
    public const string ChangedTextTags = "analysis/stTxtPara/changedTextTags";

    /// <summary>Kept chart cells and rows that now hold other words.</summary>
    public const string ChangedChartCells = "analysis/stTxtPara/changedChartCells";

    /// <summary>The preview property listing each entry's id, name, place, words and, when changed, wordsAfter.</summary>
    public const string Items = "items";
}
