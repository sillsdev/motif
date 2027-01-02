using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.WritingSystems;

namespace SIL.Motif.Host.WritingSystems;

/// <summary>One writing system, as far as the grammar is concerned.</summary>
/// <param name="Id">The language tag — the durable identity.</param>
/// <param name="Name">The display name, for a reader. Never used for identity.</param>
/// <param name="IsDefaultVernacular">
/// True for the <b>first</b> vernacular writing system, which is the one the parser actually uses. See
/// <see cref="WritingSystemInventory"/>'s remarks for why the word "first" is doing so much work.
/// </param>
/// <param name="ValidCharacterCount">
/// How many characters the writing system declares as valid, or <c>null</c> when it declares none. This is
/// not decoration: with FieldWorks' <c>AcceptUnspecifiedGraphemes</c> parser option on, this list becomes the
/// parser's phonological alphabet outright.
/// </param>
public sealed record GrammarWritingSystem(
    string Id,
    string Name,
    bool IsDefaultVernacular,
    int? ValidCharacterCount);

/// <summary>
/// The project's writing systems in the order that decides the grammar, with a digest so an Assessment can
/// record which arrangement it was computed under.
/// </summary>
/// <remarks>
/// <para>
/// <b>Writing systems are grammar inputs, not display configuration.</b> This was asserted the other way
/// round; checking it against the FieldWorks source turned up the following:
/// </para>
/// <list type="bullet">
///   <item><description>A phoneme's grapheme is stored <b>per writing system</b> — <c>PhCode.Representation</c>
///   is <c>MultiUnicode</c> (<c>MasterLCModel.xml:4452</c>).</description></item>
///   <item><description><c>HCLoader</c> builds the entire character-definition table by reading those
///   representations through <c>VernacularDefaultWritingSystem</c> (<c>HCLoader.cs:1398, 2679-2680</c>), and
///   loads the writing system's Valid Characters list as the segment inventory when
///   <c>AcceptUnspecifiedGraphemes</c> is on (<c>HCLoader.cs:2718</c>).</description></item>
///   <item><description>A lexical entry whose form is empty in that writing system is <b>excluded from the
///   grammar altogether</b> (<c>HCLoader.cs:543, 585-586</c>).</description></item>
/// </list>
/// <para>
/// <b>And "default" means "first".</b> <c>DefaultVernacularWritingSystem</c> is literally
/// <c>m_currentVernacularWritingSystems.FirstOrDefault()</c> (liblcm <c>OverridesLangProj.cs:844-849</c>), over
/// the ordered <c>CurVernWss</c> list. So <b>reordering that list silently changes the phoneme inventory and
/// can drop entries out of the grammar</b> — a grammar change that looks like a settings change.
/// </para>
/// <para>
/// That is why this exists. Without it, Motif's change summary would report "grammar unchanged" after exactly
/// the edit most likely to invalidate an Assessment while looking innocuous. Recording
/// <see cref="Digest"/> alongside an Assessment makes the arrangement part of what that Assessment claims to
/// have been computed under.
/// </para>
/// <para>
/// <b>Read-only here, deliberately.</b> This inventory only reports; adding a vernacular or analysis writing
/// system or choosing the default vernacular is a Proposal, and everything else is FieldWorks' job — see
/// <see cref="WritingSystemEditingScope"/>.
/// </para>
/// </remarks>
/// <param name="Digest">
/// Hashes the <b>ordered</b> vernacular tags, and nothing else. Order is included because it decides which
/// writing system the parser uses. <see cref="Analysis"/> writing systems are excluded because they carry
/// glosses and labels — <c>HCLoader</c> reads them for naming only, so they cannot change what the parser
/// matches. Valid-character counts are excluded too: they are reported for a reader, but a count is not an
/// identity, and hashing one would make this digest move for a reason it cannot explain.
/// </param>
public sealed record WritingSystemInventory(
    IReadOnlyList<GrammarWritingSystem> Vernacular,
    IReadOnlyList<GrammarWritingSystem> Analysis,
    string Digest)
{
    /// <summary>
    /// What Motif may change about a project's writing systems, and what stays a FieldWorks job, stated where someone
    /// looking for a lever will find it. Nothing here changes anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>To change a project's writing systems, edit them in FieldWorks.</b> Motif offers Proposal operations
    /// to add a vernacular or analysis writing system, and to choose which current vernacular one is the default
    /// (ADR 0014). Renaming, removing, or any other reordering stays in FieldWorks.
    /// </para>
    /// <para>
    /// The reason is proportion rather than difficulty. Reordering the vernacular list changes the grammar,
    /// which is Motif's business — but it also changes which alternative every multilingual field displays
    /// first, across the dictionary, the texts and every view in the application. Handing Motif a lever over
    /// project-wide configuration in order to fix a grammar-reporting problem is the wrong-sized tool, and it
    /// crosses the boundary ADR 0003 draws: FieldWorks owns the
    /// project's current state, Motif owns what a change did to it.
    /// </para>
    /// <para>
    /// So a report may tell a reader that the vernacular order explains their result. Choosing the default is a
    /// Proposal; any other change is a trip to FieldWorks, and the report should say so.
    /// </para>
    /// </remarks>
    public const string WritingSystemEditingScope =
        "Writing systems are edited in FieldWorks, apart from adding a vernacular or analysis one and choosing the " +
        "default vernacular, which compose-add-vernacular-writing-system, compose-add-analysis-writing-system, and " +
        "compose-set-default-vernacular stage as a Proposal. The vernacular order decides which one the parser " +
        "uses, so changing it changes the grammar and how every multilingual field in the project displays.";

    /// <summary>The writing system the parser actually uses, or <c>null</c> if the project declares none.</summary>
    public GrammarWritingSystem? DefaultVernacular => Vernacular.FirstOrDefault();
}

/// <summary>Reads the writing systems that bear on a grammar out of a live project.</summary>
public static class WritingSystemInventoryReader
{
    public static WritingSystemInventory Read(LcmCache cache)
    {
        if (cache is null) throw new ArgumentNullException(nameof(cache));

        var container = cache.ServiceLocator.WritingSystems;

        // Enumerated as-is: sorting here would destroy the very order this type exists to record.
        var vernacular = container.CurrentVernacularWritingSystems
            .Select((ws, index) => Describe(ws, isDefaultVernacular: index == 0))
            .ToList();

        var analysis = container.CurrentAnalysisWritingSystems
            .Select(ws => Describe(ws, isDefaultVernacular: false))
            .ToList();

        return new WritingSystemInventory(vernacular, analysis, ComputeDigest(vernacular));
    }

    private static GrammarWritingSystem Describe(CoreWritingSystemDefinition ws, bool isDefaultVernacular)
    {
        int? validCharacterCount = null;
        try
        {
            var valid = ValidCharacters.Load(ws);
            var count = valid?.AllCharacters?.Count() ?? 0;
            validCharacterCount = count > 0 ? count : null;
        }
        catch
        {
            // Missing or unparseable valid-characters is ordinary: report none declared, don't fail the inventory.
            validCharacterCount = null;
        }

        return new GrammarWritingSystem(
            Id: ws.Id ?? ws.LanguageTag ?? string.Empty,
            Name: ws.DisplayLabel ?? string.Empty,
            IsDefaultVernacular: isDefaultVernacular,
            ValidCharacterCount: validCharacterCount);
    }

    /// <summary>See <see cref="WritingSystemInventory.Digest"/>'s own doc for what this hashes and why.</summary>
    private static string ComputeDigest(IReadOnlyList<GrammarWritingSystem> vernacular)
    {
        var joined = string.Join("\n", vernacular.Select(ws => ws.Id));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }
}
