using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An agent's grammar change names no Grammar Guide section that resolves, or a caller named one that does not.</summary>
    public const string GuideCiteRequired = "guide.cite-required";
    /// <summary>Two lists share the Grammar Guide name, or two records share an abbreviation.</summary>
    public const string GdrAmbiguous = "guide.ambiguous";
    /// <summary>The exact Baseline file is missing, so no Grammar Guide section can be read.</summary>
    public const string GdrBaselineUnavailable = "guide.baseline-unavailable";
    /// <summary>The current Baseline is not the one the request named.</summary>
    public const string GdrBaselineChanged = "guide.baseline-changed";
    /// <summary>A style in the project is based on itself, so no style can be resolved.</summary>
    public const string GdrStyleCycle = "guide.style-cycle";
    /// <summary>A project path for a link names more than one object.</summary>
    public const string GdrLinkAmbiguous = "guide.link-ambiguous";
    /// <summary>A project path for a link names an object no FieldWorks tool opens.</summary>
    public const string GdrLinkNoTool = "guide.link-no-tool";
    /// <summary>A project path for a link names nothing in the project.</summary>
    public const string GdrLinkNotFound = "guide.link-not-found";
    /// <summary>A link's project path is not a path to an object.</summary>
    public const string GdrLinkPathInvalid = "guide.link-path-invalid";
    /// <summary>A guide show request named no section.</summary>
    public const string GdrEmptyId = "guide.empty-id";
    /// <summary>One page of the Grammar Guide claims check is larger than a reply may be; a smaller <c>--limit</c> or <c>--out</c> reads it.</summary>
    public const string GdrCheckOverBudget = "guide.check-over-budget";
    /// <summary>A section's FieldWorks Markdown is larger than a reply may be; it goes to a file with <c>--out</c>.</summary>
    public const string GdrShowOverBudget = "guide.show-over-budget";
    /// <summary>The file for a section's FieldWorks Markdown exists already or cannot be written.</summary>
    public const string GdrShowOutUnwritable = "guide.show-out-unwritable";
    /// <summary>The project has no Baseline to read the Grammar Guide from.</summary>
    public const string GdrNoBaseline = "guide.no-baseline";
    /// <summary>No Grammar Guide section has that id or number.</summary>
    public const string GdrNotFound = "guide.not-found";
    /// <summary>One section row of query guide is larger than the read budget on its own.</summary>
    public const string GuideRowOverBudget = "guide.row-over-budget";
    /// <summary>The guide column of words or readings is refused at a draft: or retire: state, which holds no Guide.</summary>
    public const string GuideAtBaselineOnly = "guide.at-baseline-only";
    public const string GdrRecordMoved = "guide.record-moved";
    /// <summary>The title given for a new Grammar Guide section is empty, spans lines or names an unknown writing system.</summary>
    public const string GdrTitleInvalid = "guide.title-invalid";
    /// <summary>The project's Guide list still has its old name, which Motif reads but does not add to.</summary>
    public const string GdrListNotWritable = "guide.list-not-writable";
    /// <summary>The Markdown given for a Grammar Guide section cannot be read.</summary>
    public const string GdrMarkdownInvalid = "guide.markdown-invalid";
    /// <summary>The new parent of a moved section is the section itself or one of its descendants.</summary>
    public const string GdrMoveCycle = "guide.move-cycle";
    /// <summary>The Draft already holds a move of the section, or the section is no longer where the move found it.</summary>
    public const string GdrMoveStale = "guide.move-stale";
    /// <summary>A moved section names both a sibling to follow and a sibling to precede, or a sibling outside the new parent.</summary>
    public const string GdrMovePosition = "guide.move-position";
    /// <summary>A Grammar Guide judgement call is missing its option or its reason.</summary>
    public const string GdrDecisionInvalid = "guide.decision-invalid";
    /// <summary>A row of a batch of judgement calls cannot be read or staged, so the whole batch was refused and nothing was staged.</summary>
    public const string GdrDecisionsInvalid = "guide.decisions-invalid";
    /// <summary>The text for a Grammar Guide section uses wording the Guide's don't-use rules refuse; every hit is in the facts.</summary>
    public const string GuideWording = "guide.wording";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGuide() =>
    [
        Spec(RefusalCodes.GuideCiteRequired, FailureReason.InvalidArgument, NextStep.Repeat(("guide", NextArg.Literal("<section-id>")))),
        Spec(RefusalCodes.GdrAmbiguous, FailureReason.Refused),
        Spec(RefusalCodes.GdrBaselineChanged, FailureReason.Refused),
        Spec(RefusalCodes.GdrBaselineUnavailable, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.GdrEmptyId, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrLinkAmbiguous, FailureReason.Refused),
        Spec(RefusalCodes.GdrLinkNoTool, FailureReason.Refused),
        Spec(RefusalCodes.GdrLinkNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.GdrLinkPathInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrNoBaseline, FailureReason.NotFound),
        Spec(RefusalCodes.GdrCheckOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.GdrShowOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.GdrShowOutUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrNotFound, FailureReason.NotFound, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.GuideRowOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.GuideAtBaselineOnly, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrRecordMoved, FailureReason.Refused),
        Spec(RefusalCodes.GdrMarkdownInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrTitleInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrListNotWritable, FailureReason.Refused),
        Spec(RefusalCodes.GdrDecisionInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GdrDecisionsInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GdrMoveCycle, FailureReason.InvalidArgument, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.GdrMoveStale, FailureReason.Refused,
            Command("guide show", Caller("project"), ("id", NextArg.Caller("id")), ("as_of", NextArg.Fact("draftName")))),
        Spec(RefusalCodes.GdrMovePosition, FailureReason.InvalidArgument, Command("guide list", Caller("project"))),
        Spec(RefusalCodes.GuideWording, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GdrStyleCycle, FailureReason.StoreInconsistent, NextStep.PersonStep()),
    ];
}
