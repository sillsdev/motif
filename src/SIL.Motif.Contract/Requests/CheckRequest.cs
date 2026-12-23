using System.Collections.Generic;

namespace SIL.Motif.Contract.Requests;

/// <summary>Tries a Draft on named words without keeping anything.</summary>
/// <param name="ProjectPath">The path to the FieldWorks project data file.</param>
/// <param name="Draft">A Draft name or a Proposal id.</param>
/// <param name="Words">The words whose readings are compared before and after the Draft.</param>
/// <param name="Never">Forms that must not parse once the Draft is in.</param>
public sealed record CheckRequest(string ProjectPath, string Draft, IReadOnlyList<string> Words,
    IReadOnlyList<string>? Never = null);
