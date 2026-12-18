using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A rewrite-lexeme-form intent gave both <c>entries</c> and <c>where</c>, or neither.</summary>
    public const string RewriteLexemeFormChooseOne = "rewrite-lexeme-form.choose-one";
    /// <summary>A rewrite-lexeme-form pattern is not a valid .NET regular expression.</summary>
    public const string RewriteLexemeFormPatternInvalid = "rewrite-lexeme-form.pattern-invalid";
    /// <summary>The pattern ran past its time limit on one form, so nothing was staged.</summary>
    public const string RewriteLexemeFormPatternTimeout = "rewrite-lexeme-form.pattern-timeout";
    /// <summary>The <c>where</c> of a rewrite-lexeme-form pattern is not a valid <c>query entries --where</c> expression.</summary>
    public const string RewriteLexemeFormWhereInvalid = "rewrite-lexeme-form.where-invalid";
    /// <summary>No entry the <c>where</c> selects has a lexeme form the pattern matches, so nothing would change.</summary>
    public const string RewriteLexemeFormPatternMatchesNothing = "rewrite-lexeme-form.pattern-matches-nothing";
    /// <summary>The replacement turns a lexeme form into an empty form.</summary>
    public const string RewriteLexemeFormEmptyForm = "rewrite-lexeme-form.empty-form";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsRewriteLexemeForm() =>
    [
        Spec(RefusalCodes.RewriteLexemeFormChooseOne, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormPatternInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormPatternTimeout, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormWhereInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormPatternMatchesNothing, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormEmptyForm, FailureReason.InvalidArgument, NextStep.Repeat()),
    ];
}
