namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string EvidenceUnknownTier = "evidence.unknown-tier";
    /// <summary>The export file could not be written, so nothing was left at the path.</summary>
    public const string EvidenceOutUnwritable = "evidence.out-unwritable";
    /// <summary>A decision evidence record was staged without its decisionEvidence entry.</summary>
    public const string EvidenceMissing = "evidence.missing";
    /// <summary>A decision evidence record names something that is not an existing wordform or analysis.</summary>
    public const string EvidenceWrongTarget = "evidence.wrong-target";
    /// <summary>A word form given for an Expected Ambiguity row is empty, too long, spans lines or holds the row separator.</summary>
    public const string EvidenceFormInvalid = "evidence.form-invalid";
    /// <summary>A row names no Grammar Guide section, so it has no evidence; every row needs at least one.</summary>
    public const string EvidenceGuideMissing = "evidence.guide-missing";
    /// <summary>A Grammar Guide section a row names is not in the Baseline's Guide, or is an evidence sub-item rather than a section.</summary>
    public const string EvidenceGuideUnresolved = "evidence.guide-unresolved";
    /// <summary>A Grammar Guide section a row cites has no typed source, so the row would rest on nothing a reviewer can check.</summary>
    public const string EvidenceSourceMissing = "evidence.source-missing";
    /// <summary>A clear call named a row staged by someone else; a caller may clear only its own rows.</summary>
    public const string EvidenceNotYours = "evidence.not-yours";
    /// <summary>The file of rows could not be read, or holds no rows.</summary>
    public const string EvidenceFileInvalid = "evidence.file-invalid";
}
