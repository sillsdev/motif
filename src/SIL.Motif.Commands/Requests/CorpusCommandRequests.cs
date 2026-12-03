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

/// <summary>Adds one Document to a Corpus from a file or URL.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="CorpusId">The Corpus the Document joins.</param>
/// <param name="DocumentId">The stable identity the Document is known by.</param>
/// <param name="FileOrUrl">The file path or URL the Document text is read from.</param>
/// <param name="Title">Optional title shown for the Document.</param>
/// <param name="Licence">Optional licence for this Document when it differs from the Corpus.</param>
/// <param name="Capabilities">Optional licence capabilities for this Document.</param>
public sealed record AddDocumentRequest(
    string FwDataPath,
    string ProductVersion,
    string CorpusId,
    string DocumentId,
    string FileOrUrl,
    string? Title,
    string? Licence,
    LicenceCapabilities? Capabilities);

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

/// <summary>Selects a Document for the shared read-only corpus viewer.</summary>
public sealed record OpenCorpusDocumentRequest(string FwDataPath, string ProductVersion, string CorpusId, string DocumentId);

/// <summary>Selects a byte range bound to an exact Document hash.</summary>
public sealed record CorpusRangeRequest(string FwDataPath, string ProductVersion, string CorpusId,
    string DocumentId, string Sha256, long Offset, int Length);

/// <summary>UTF-8 bytes returned for a hash-bound Document range.</summary>
public sealed record CorpusRangeResponse(string Sha256, long Offset, byte[] Bytes);

/// <summary>One pasted Document with its supplied identity and provenance.</summary>
public sealed record PasteCorpusDocumentRequest(string FwDataPath, string ProductVersion, string CorpusId,
    string DocumentId, string Title, string Text, string? Licence, LicenceCapabilities? Capabilities,
    System.Collections.Generic.IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>Rebuilds the project Corpus index from its published sidecars.</summary>
public sealed record RebuildCorpusIndexRequest(string FwDataPath, string ProductVersion);

/// <summary>Reports how many published Corpora were indexed.</summary>
public sealed record RebuildCorpusIndexResponse(int CorpusCount);
