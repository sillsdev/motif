namespace SIL.Motif.Contract.Requests;

/// <summary>A request to write a copy of a FieldWorks project that may be published.</summary>
/// <param name="ProjectPath">The saved <c>.fwdata</c> of the working project, which is only read.</param>
/// <param name="To">The <c>.fwdata</c> path of the copy, in a folder that is missing or empty.</param>
/// <param name="KeepLabel">Keep the issues that carry this label; null leaves out every issue.</param>
public sealed record ProjectPublishRequest(string ProjectPath, string To, string? KeepLabel = null);

/// <summary>A request to read which issues a project file holds.</summary>
/// <param name="ProjectPath">The <c>.fwdata</c> to read.</param>
public sealed record ProjectPublishCheckRequest(string ProjectPath);
