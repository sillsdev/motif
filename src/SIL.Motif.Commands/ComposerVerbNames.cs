using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Commands;

/// <summary>
/// The one place that turns a composer name recorded in a Proposal's provenance into the CommandCatalog verb a person or
/// agent types. A provenance with no single verb, such as the pending-change edits, has no name here and reads as
/// <see cref="OperationComposers.Unknown"/>.
/// </summary>
internal static class ComposerVerbNames
{
    private static readonly IReadOnlyDictionary<string, string> VerbByProvenance = Build();

    private static Dictionary<string, string> Build()
    {
        var map = ProposalCommands.DraftComposers.Values
            .ToDictionary(definition => definition.Composer, definition => definition.Verb, StringComparer.Ordinal);
        map[RecordImportProvenance.ComposerName] = RecordImportVerb;
        return map;
    }

    /// <summary>The catalog verb the record import runs under.</summary>
    internal const string RecordImportVerb = "import";

    /// <summary>The verb for a recorded composer name, or null when no single catalog verb made it.</summary>
    internal static string? Of(string provenanceName) => VerbByProvenance.GetValueOrDefault(provenanceName);

    /// <summary>Every verb <c>--composer</c> accepts, sorted, with <see cref="OperationComposers.Unknown"/> last.</summary>
    internal static IReadOnlyList<string> Known { get; } =
        [.. VerbByProvenance.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), OperationComposers.Unknown];

    /// <summary>Whether the catalog holds the verb.</summary>
    internal static bool InCatalog(string verb) => CommandCatalog.All.Any(command => command.Name == verb);
}
