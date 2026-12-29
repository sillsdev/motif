using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The result of capturing a Baseline from a project's saved <c>.fwdata</c>. <c>SourceIndexNote</c> is set only when a
/// foreground-only capture could not build the Source index and left it pending-foreground.
/// </summary>
public sealed record BaselineCaptureResponse(
    BaselineToken Token,
    string FwDataPath,
    DateTimeOffset SourceLastWriteUtc,
    bool FieldWorksHeldProject,
    bool ReusedExistingBytes,
    KnownProjectRegistrationFailure? RegistrationFailure = null,
    string? SourceIndexNote = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Warnings = null);

/// <summary>Explains why a published Baseline could not be added to the machine's known-project registry.</summary>
public sealed record KnownProjectRegistrationFailure(string Message);
