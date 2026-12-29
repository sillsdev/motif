namespace SIL.Motif.Contract.Responses;

/// <summary>Names of the effect that lists the segments an edit of one paragraph's text removes.</summary>
public static class RemovedSegmentViews
{
    /// <summary>The effect field; its changes are keyed by segment id and hold the removed baseline text.</summary>
    public const string Field = "analysis/stTxtPara/removedSegments";

    /// <summary>The preview property listing, in paragraph order, the removed segments whose work is lost.</summary>
    public const string Work = "work";
}
