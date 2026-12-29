namespace SIL.Motif.Contract.Responses;

/// <summary>Names of the effects that list what a change of a paragraph's text does to a person's work on its words.</summary>
public static class ParagraphAnnotationViews
{
    /// <summary>Word choices lost in kept segments; changes are keyed by segment id and hold the words.</summary>
    public const string LostWordChoices = "analysis/stText/lostWordChoices";

    /// <summary>Removed text tags; changes are keyed by tag id and hold the words.</summary>
    public const string RemovedTextTags = "analysis/stText/removedTextTags";

    /// <summary>Removed chart cells and markers of every kind, and removed rows; changes are keyed by id and hold the words.</summary>
    public const string RemovedChartCells = "analysis/stText/removedChartCells";

    /// <summary>Kept text tags that now stand on other words.</summary>
    public const string ChangedTextTags = "analysis/stText/changedTextTags";

    /// <summary>Kept chart cells that now read differently or stand in another row.</summary>
    public const string ChangedChartCells = "analysis/stText/changedChartCells";

    /// <summary>The preview property listing each entry's id, name, place, words and, when changed, wordsAfter.</summary>
    public const string Items = "items";
}
