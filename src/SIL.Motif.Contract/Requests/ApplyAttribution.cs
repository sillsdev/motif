namespace SIL.Motif.Contract.Requests;

/// <summary>The Apply modes a Receipt or applied-log entry records: <c>person</c>, <c>autonomous</c>, or <c>unknown</c> for legacy records without a mode.</summary>
public static class ApplyModes
{
    /// <summary>A person applied it: the default, and the only mode the window records.</summary>
    public const string Person = "person";

    /// <summary>An agent applied it under its own authority and must say why.</summary>
    public const string Autonomous = "autonomous";

    /// <summary>A legacy Receipt or format-1 applied-log entry recorded before the mode existed.</summary>
    public const string Unknown = "unknown";

    /// <summary>The mode a Receipt records for <paramref name="actor"/>.</summary>
    public static string Of(Actor actor) => actor.IsAgent ? Autonomous : Person;

    /// <summary>Whether <paramref name="mode"/> is one of the two modes.</summary>
    public static bool IsKnown(string? mode) => mode is Person or Autonomous;
}

/// <summary>What the actor said; who applied is the request's <see cref="Actor"/>.</summary>
/// <param name="Message">
/// The message the Receipt records. Required of an agent; for a person <see langword="null"/> means the
/// Proposal's label.
/// </param>
/// <param name="WriteNote">Whether Apply also writes one Notebook record in the same unit of work.</param>
public sealed record ApplyAttribution(string? Message = null, bool WriteNote = false);
