namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A pattern's form, narrowing object or section is not usable: fewer than two forms, an object of the wrong class, a repeated form, a morph every form shares, or a pattern already retired.</summary>
    public const string GuidePatternInvalid = "guide-pattern.invalid";
    /// <summary>No ambiguity pattern has the id given.</summary>
    public const string GuidePatternNotFound = "guide-pattern.not-found";
    /// <summary>An agent may retire only patterns it staged itself, and never a person's.</summary>
    public const string GuidePatternNotYours = "guide-pattern.not-yours";
}
