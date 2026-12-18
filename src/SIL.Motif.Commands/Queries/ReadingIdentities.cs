using System.Collections.Immutable;
using SIL.Motif.Host;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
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

    /// <summary>
    /// Pre-resolves every unique morph in <paramref name="index"/> so <see cref="ParsedReadings"/> can release the
    /// backing project cache immediately without losing identity or entry resolution on lazy or evicted words.
    /// </summary>
    internal static IReadingIdentity Freeze(IReadingIdentity identity, RealizesParseIndex index, bool needEntries)
    {
        if (identity is not Lcm lcm) return identity;
        var morphs = new Dictionary<(string Form, string Msa, string? InflType), ReadingMorpheme>();
        var entries = needEntries ? new Dictionary<string, string?>(StringComparer.Ordinal) : null;
        foreach (var word in index.Words.Values)
            foreach (var analysis in word.Analyses)
                foreach (var morph in analysis.Morphs)
                {
                    var key = (morph.Form, morph.Msa, morph.InflType);
                    if (!morphs.ContainsKey(key)) morphs.Add(key, lcm.ResolveMorph(morph.Form, morph.Msa, morph.InflType));
                    if (entries is not null && !entries.ContainsKey(morph.Form)) entries.Add(morph.Form, lcm.EntryOf(morph.Form));
                }
        return new Frozen(morphs, entries);
    }

    private sealed class Lcm(ReadingIdentityResolver resolver) : IReadingIdentity
    {
        public string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs, SignatureForm form) => resolver.Identity(morphs, form == SignatureForm.Morphs);

        public string? EntryOf(string form) => resolver.EntryOf(form);

        public ReadingMorpheme ResolveMorph(string form, string msa, string? inflType) => resolver.ResolveMorph(form, msa, inflType);

        public void Dispose() => resolver.Dispose();
    }

    private sealed class Frozen(
        Dictionary<(string Form, string Msa, string? InflType), ReadingMorpheme> morphs,
        Dictionary<string, string?>? entries) : IReadingIdentity
    {
        public string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> list, SignatureForm form)
        {
            var resolved = ImmutableArray.CreateBuilder<ReadingMorpheme>(list.Count);
            foreach (var item in list)
            {
                var morpheme = morphs[item];
                resolved.Add(form == SignatureForm.Morphs ? morpheme with { AllomorphId = null } : morpheme);
            }
            return new ReadingSignature(resolved.MoveToImmutable()).Id;
        }

        public string? EntryOf(string form) => entries is not null && entries.TryGetValue(form, out var entry) ? entry : null;

        public void Dispose() { }
    }
}
