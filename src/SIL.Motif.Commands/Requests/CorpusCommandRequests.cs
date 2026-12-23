using System;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Commands.Requests;

/// <summary>Describes an empty Corpus and records its provenance, tokenisation and licence capabilities.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="CorpusId">The stable identity the Corpus is known by.</param>
/// <param name="Description">A short description of what the Corpus holds.</param>
/// <param name="Uri">Where the Corpus came from, when it has an address.</param>
/// <param name="Licence">The licence the Corpus is distributed under.</param>
/// <param name="Capabilities">What the licence permits, with the basis for each answer.</param>
/// <param name="Tokeniser">The name of the tokeniser that splits its text into words.</param>
/// <param name="TokeniserVersion">The version of that tokeniser.</param>
/// <param name="TokeniserNotes">Optional notes on how the text was tokenised.</param>
/// <param name="RetrievedUtc">When the Corpus was retrieved, when known.</param>
public sealed record AddCorpusRequest(
    string FwDataPath,
    string ProductVersion,
    string CorpusId,
    string Description,
    string? Uri,
    string? Licence,
    LicenceCapabilities Capabilities,
    string Tokeniser,
    string TokeniserVersion,
    string? TokeniserNotes,
    DateTimeOffset? RetrievedUtc = null);

/// <summary>Adds a Corpus and its Documents from a bundle.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="BundlePath">The path of the Corpus bundle to add.</param>
public sealed record AddCorpusBundleRequest(string FwDataPath, string ProductVersion, string BundlePath);

public sealed record ListCorporaRequest(string FwDataPath, string ProductVersion);

/// <summary>Selects one retained corpus by its exact identity.</summary>
/// <param name="FwDataPath">The recorded project path.</param>
/// <param name="ProductVersion">The Motif product version writing the store.</param>
/// <param name="CorpusId">The exact stored corpus identity.</param>
public sealed record ShowCorpusRequest(string FwDataPath, string ProductVersion, string CorpusId);
