using SIL.Motif.Host;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>The identity of readings read against one grammar's project, the signature a Trial compares.</summary>
internal interface IReadingIdentity : IDisposable
{
    /// <summary>The canonical identity digest of a reading made of these morphs (form id, analysis id, inflection type id).</summary>
    string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs, SignatureForm form);

    /// <summary>The entry that owns an allomorph in this grammar's project, as the digest names it; null when the project does not know the allomorph.</summary>
    string? EntryOf(string form);
}

/// <summary>Opens the identity reader of a grammar file; a test puts its own in force through <see cref="OpenHook"/>.</summary>
internal static class ReadingIdentities
{
    /// <summary>Replaces how a grammar's project file is opened.</summary>
    internal static readonly TestHook<Func<string, IReadingIdentity>> OpenHook = new();

    private static IReadingIdentity Open(string path) => (OpenHook.Value ?? (file => new Lcm(ReadingIdentityResolver.Open(file))))(path);

    /// <summary>Opens the reader, turning a missing, locked or unreadable project into a refusal that names it.</summary>
    internal static IReadingIdentity OpenOrRefuse(string path)
    {
        try
        {
            return Open(path);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or QueryRefusalException))
        {
            throw new QueryRefusalException(new Refusal(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument,
                $"--vs compares each reading's identity, which needs the project '{path}' opened, and it could not be: {exception.Message}"));
        }
    }

    private sealed class Lcm(ReadingIdentityResolver resolver) : IReadingIdentity
    {
        public string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs, SignatureForm form) => resolver.Identity(morphs, form == SignatureForm.Morphs);

        public string? EntryOf(string form) => resolver.EntryOf(form);

        public void Dispose() => resolver.Dispose();
    }
}
