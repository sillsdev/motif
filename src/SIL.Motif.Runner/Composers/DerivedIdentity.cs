using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Ids derived from what an intent says, so composing it on a scratch copy and on the live project gives the same operations.
/// </summary>
public static class DerivedIdentity
{
    /// <summary>A version-8 style id from the role and two strings; the same inputs always give the same id.</summary>
    public static CanonicalId Derive(string role, string first, string second) => DerivedId.Derive(role, first, second);
}
