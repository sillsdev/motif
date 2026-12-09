namespace SIL.Motif.Commands.Requests;

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller. Its grammar is parsed over its Active corpus Sources (a stored parse index is loaded, else one is built) to measure each type, and its Motif store supplies word type dispositions when it exists.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="LedgerPath">The lane ledger TSV: the eight columns word, tokens, state, expected_readings, class, evidence, provenance, grammar_revision.</param>
/// <param name="SidecarPath">The ledger's sidecar JSON, which pins the tokenizer, fold, normalization, grammar revision, row count and token sum.</param>
/// <param name="FrequencyPath">The pinned frequency list: two tab-separated columns of word and count, or a JSON object of word to count.</param>
/// <param name="FrequencyFormat">tsv (the default; a .json file is read as json), tsv-header when the first line is a header, or json.</param>
/// <param name="AuditDirectory">A frozen audit sample directory; without it the Correct check is unmeasured.</param>
/// <param name="ProtectedSetPath">A protected-set file; without it the Stable check is unmeasured.</param>
/// <param name="Limit">The most recurring Open types to rank, from 1 to 200. Leave it out and the answer fills the read budget with ranked rows and mechanisms, and says how many it left out; a limit that does not fit is refused unless Out is given.</param>
/// <param name="Tokens">Also report the share of eligible tokens carried by Open singletons.</param>
/// <param name="Out">A file to write the whole answer to; the reply is then its header and receipt. An answer over the read budget is refused without one.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
public sealed record CoverageRequest(
    string FwDataPath, string ProductVersion, string LedgerPath, string SidecarPath, string FrequencyPath,
    string? FrequencyFormat = null, string? AuditDirectory = null, string? ProtectedSetPath = null, int? Limit = null,
    bool Tokens = false, string? Out = null, bool Force = false);
