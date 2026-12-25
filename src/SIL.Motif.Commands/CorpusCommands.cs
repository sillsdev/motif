using SIL.Motif.Contract.Responses;
using System;
using System.Collections.Generic;
using System.IO;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands;

/// <summary>Stores and reads corpora: <c>source add</c>, with its bundle option, is how text gets into Motif.</summary>
public static class CorpusCommands
{
    /// <summary>The Corpus store for one project — over the same gated database a verb already opened.</summary>
    public static ICorpusStore StoreFor(MotifDatabase database) => new SqliteCorpusStore(database);

    /// <summary>Create an empty Corpus with its origin and tokenisation recorded.</summary>
    public static CommandOutcome<CorpusAddedResponse> AddCorpus(AddCorpusRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var ingestion = new CorpusIngestion(StoreFor(database));

                var provenance = new CorpusProvenance(
                    new CorpusOrigin(
                        request.Description, request.Uri, request.RetrievedUtc ?? DateTimeOffset.UtcNow,
                        request.Licence, request.Capabilities),
                    new TokenisationRecord(request.Tokeniser, request.TokeniserVersion, request.TokeniserNotes ?? ""));

                ingestion.AddCorpus(request.CorpusId, provenance);

                var derivationNote = request.Capabilities.PermitsDerivedArtefacts
                    ? "Derived works (n-gram models, published word lists) are permitted. Basis: " +
                        request.Capabilities.Basis
                    : request.Capabilities.WhyDerivedArtefactsAreNotPermitted(request.Description);

                return CommandOutcome<CorpusAddedResponse>.Success(new CorpusAddedResponse(
                    request.CorpusId, request.Description, request.Uri, request.Licence, request.Tokeniser,
                    request.TokeniserVersion, derivationNote));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return CommandOutcome<CorpusAddedResponse>.Refused(new Refusal(
                    "corpus.invalid", FailureReason.InvalidArgument, ex.Message,
                    Fact(("corpusId", request.CorpusId))));
            }
        });
    }

    /// <summary>Take in a whole corpus bundle written by a fetching tool.</summary>
    public static CommandOutcome<CorpusBundleAddedResponse> AddBundle(AddCorpusBundleRequest request, Actor? actor = null)
    {
        if (actor is not null && ReadFileGuard.Check(request.BundlePath, request.FwDataPath, actor, argument: "bundle") is { } bundleRefused)
            return CommandOutcome<CorpusBundleAddedResponse>.Refused(bundleRefused);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var bundle = CorpusBundle.ReadFile(request.BundlePath);
                if (actor is not null && ReadFileGuard.CheckBundleSources(bundle, request.FwDataPath, actor) is { } sourceRefused)
                    return CommandOutcome<CorpusBundleAddedResponse>.Refused(sourceRefused);
                var ingestion = new CorpusIngestion(StoreFor(database));
                var corpus = ingestion.AddBundleAsync(bundle).GetAwaiter().GetResult();

                var accuracyNote = corpus.Provenance.SupportsAccuracyClaims
                    ? "This corpus is attested, so accuracy figures may be computed over it."
                    : corpus.Provenance.WhyAccuracyIsNotComputable();

                return CommandOutcome<CorpusBundleAddedResponse>.Success(new CorpusBundleAddedResponse(
                    corpus.CorpusId, corpus.Documents.Count, corpus.Provenance.Origin.Description,
                    corpus.Provenance.Origin.Licence, corpus.DescribeDerivationRestrictions(), accuracyNote));
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException
                                          or ArgumentException or IOException)
            {
                var isAgent = actor?.IsAgent == true;
                return CommandOutcome<CorpusBundleAddedResponse>.Refused(new Refusal(
                    "corpus.bundle-invalid", FailureReason.InvalidArgument,
                    isAgent ? "The corpus bundle could not be read or is invalid." : ex.Message,
                    Fact(("bundlePath", isAgent ? Path.GetFileName(request.BundlePath) : request.BundlePath))));
            }
        });
    }

    /// <summary>Every stored Corpus, with its size and what may be done with it.</summary>
    public static CommandOutcome<CorpusListProjection> ListCorpora(ListCorporaRequest request) =>
        ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<CorpusListProjection>.Success(new([])),
            (database, _) =>
            CommandOutcome<CorpusListProjection>.Success(BuildCorpusList(database)));

    private static CorpusListProjection BuildCorpusList(MotifDatabase database)
        => CorpusProjectionQuery.List(StoreFor(database));

    /// <summary>One Corpus in full: provenance, every Document, and what each is licensed for.</summary>
    public static CommandOutcome<CorpusDetailProjection> ShowCorpus(ShowCorpusRequest request) =>
        ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<CorpusDetailProjection>.Refused(new Refusal("corpus.not-found", FailureReason.NotFound, $"Corpus '{request.CorpusId}' not found. Run 'corpora' to see what is there.")),
            (database, _) =>
        {
            var projection = CorpusProjectionQuery.Detail(StoreFor(database), request.CorpusId);
            return projection is not null
                ? CommandOutcome<CorpusDetailProjection>.Success(projection)
                : CommandOutcome<CorpusDetailProjection>.Refused(new Refusal(
                    "corpus.not-found", FailureReason.NotFound,
                    $"No corpus '{request.CorpusId}' in store.", Fact(("corpusId", request.CorpusId))));
        });

    private static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }
}
