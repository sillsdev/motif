namespace SIL.Motif.Contract.Requests;

/// <summary>A request to write a copy of a FieldWorks project that may be published.</summary>
/// <param name="ProjectPath">The saved <c>.fwdata</c> of the working project, which is only read.</param>
/// <param name="To">The <c>.fwdata</c> path of the copy, in a folder that is missing or empty.</param>
/// <param name="KeepLabel">Keep the issues that carry this label; null leaves out every issue.</param>
/// <param name="ExcludeTexts">GUIDs or titles of additional Texts to strip from the copy.</param>
/// <param name="DropTexts">Strip every Text from the copy.</param>
/// <param name="PrivateWords">Words or names (matched case-insensitively, including inside longer words) that must not appear anywhere in the copy; never stored.</param>
public sealed record ProjectPublishRequest(
    string ProjectPath,
    string To,
    string? KeepLabel = null,
    IReadOnlyList<string>? ExcludeTexts = null,
    bool DropTexts = false,
    IReadOnlyList<string>? PrivateWords = null);

/// <summary>A request to read which issues a project file holds.</summary>
/// <param name="ProjectPath">The <c>.fwdata</c> to read.</param>
/// <param name="PrivateWords">Words or names (matched case-insensitively, including inside longer words) that must not appear anywhere in the project files; never stored.</param>
public sealed record ProjectPublishCheckRequest(
    string ProjectPath,
    IReadOnlyList<string>? PrivateWords = null);
