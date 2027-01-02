namespace SIL.Motif.Contract.Responses;

/// <summary>A kept issue whose title or description names issues that were left out.</summary>
public sealed record PublishedMention(string Issue, IReadOnlyList<string> Names);

/// <summary>The links a kept issue holds, for a person to check before publishing.</summary>
public sealed record PublishedLinks(string Issue, IReadOnlyList<string> Targets);

/// <summary>One kind of thing in the copy that may name a person or a machine, with every place it is.</summary>
public sealed record PublishWarning(string Kind, int Count, IReadOnlyList<string> Places);

/// <summary>One kind of thing that was cut from the copy, with the first ten places it was cut.</summary>
public sealed record PublishCleaned(string Kind, int Count, IReadOnlyList<string> Places);

/// <summary>A copy of a project that may be published. Each list holds at most 100 items.</summary>
/// <param name="SourcePath">The full path of the working project.</param>
/// <param name="FwDataPath">The full path of the copy's <c>.fwdata</c>.</param>
/// <param name="LeftOut">How many issues the copy does not hold.</param>
/// <param name="Kept">How many issues the copy holds.</param>
/// <param name="KeptIssues">The ids of the kept issues.</param>
/// <param name="ParentLeftOut">The kept issues whose parent was left out.</param>
/// <param name="Mentions">The kept issues that name a left-out issue, to be checked by a person.</param>
/// <param name="Links">The file, web and FieldWorks links in the kept issues.</param>
/// <param name="FieldWorksOpen">Whether FieldWorks had the project open, so that only its last saved state is in the copy.</param>
/// <param name="Warnings">What to read before publishing, by kind.</param>
/// <param name="UnresolvedMediaLinks">Linked files the copy names and does not hold.</param>
/// <param name="LinksRemoved">How many hyperlinks to left-out issues were taken out of the copy; their text stays.</param>
/// <param name="Cleaned">What was cut from the copy, by kind; the working project keeps it.</param>
/// <param name="CopiedFiles">Every file in the copy's folder, as paths relative to it.</param>
/// <param name="NotCopied">What lies beside a project that the copy does not take.</param>
/// <param name="StrippedTexts">How many Texts were stripped from the copy (Motif decision Texts, excluded Texts, or all Texts with <c>--drop-texts</c>).</param>
/// <param name="PrivateWordsNote">One-line note when <c>--private-word</c> was omitted.</param>
public sealed record ProjectPublishedResponse(
    string SourcePath,
    string FwDataPath,
    int LeftOut,
    int Kept,
    IReadOnlyList<string> KeptIssues,
    IReadOnlyList<string> ParentLeftOut,
    IReadOnlyList<PublishedMention> Mentions,
    IReadOnlyList<PublishedLinks> Links,
    bool FieldWorksOpen,
    IReadOnlyList<PublishWarning> Warnings,
    int UnresolvedMediaLinks,
    int LinksRemoved,
    IReadOnlyList<PublishCleaned> Cleaned,
    IReadOnlyList<string> CopiedFiles,
    string NotCopied,
    int StrippedTexts = 0,
    string? PrivateWordsNote = null);

/// <summary>One issue a project file holds.</summary>
/// <param name="Id">The issue's id.</param>
/// <param name="Title">Its title.</param>
/// <param name="OtherFields">What it holds besides number, title, status and description.</param>
public sealed record PublishCheckIssue(string Id, string Title, IReadOnlyList<string> OtherFields);

/// <summary>The issues a project file holds. The list holds at most 50 items.</summary>
/// <param name="FwDataPath">The file that was read.</param>
/// <param name="IssueCount">How many issues it holds.</param>
/// <param name="WithOtherFields">How many of them hold more than number, title, status and description.</param>
/// <param name="UnnumberedRecords">How many records hold issue fields but no number.</param>
/// <param name="Issues">The issues, those holding other fields first.</param>
/// <param name="PrivateWordsNote">One-line note when <c>--private-word</c> was omitted.</param>
public sealed record ProjectPublishCheckResponse(
    string FwDataPath,
    int IssueCount,
    int WithOtherFields,
    int UnnumberedRecords,
    IReadOnlyList<PublishCheckIssue> Issues,
    string? PrivateWordsNote = null);
