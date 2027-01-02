namespace SIL.Motif.Commands.Catalog;

/// <summary>
/// Metadata for composers and Guide citations that CLI help and <see cref="CommandCatalog"/> read without
/// initializing <see cref="ProposalCommands"/> or registering operation handlers.
/// </summary>
public static class ComposerCatalog
{
    private static readonly Lazy<IReadOnlyList<ComposerDescriptor>> DescriptorsLazy = new(() =>
        ComposerDefinitions.All.Select(definition => new ComposerDescriptor(definition)).ToArray());

    /// <summary>What front ends need to offer each typed composer definition, in definition order.</summary>
    public static IReadOnlyList<ComposerDescriptor> Descriptors => DescriptorsLazy.Value;

    // The verbs besides the typed composers that stage a grammar change and so take --guide.
    private static readonly string[] GuideCitingVerbs =
        ["compose", "compose-batch", "add-set-gloss", "add-delete-lexeme-form", "promote-gloss", "import", "forms transduce"];

    // These write only Sources or corpus text, which the parser does not load.
    internal static readonly string[] GuideExemptComposers =
    [
        "compose-add-source", "compose-set-source-name", "compose-set-source-context",
        "compose-set-source-versification", "compose-set-source-status", "compose-set-source-path",
        "compose-set-occurrence-approval",
        "compose-author-text", "compose-delete-text", "compose-set-text-name", "compose-edit-text-notes", "compose-delete-text-segment-note",
        "compose-set-text-occurrence-analysis", "compose-author-wordform",
    ];

    /// <summary>Whether the command named <paramref name="name"/> can cite Guide sections for what it stages.</summary>
    public static bool CitesGuideSections(string name) =>
        ComposerIndex.ByVerb.ContainsKey(name) || GuideCitingVerbs.Contains(name, StringComparer.Ordinal);

    /// <summary>Whether an agent must cite a Guide section to stage with the command named <paramref name="name"/>.</summary>
    public static bool RequiresGuideCitation(string name) =>
        CitesGuideSections(name) && !GuideExemptComposers.Contains(name, StringComparer.Ordinal);

    /// <summary>The CLI command that routes <paramref name="verb"/> when it is not a CLI verb of its own; null otherwise.</summary>
    public static string? CliRouteOf(string verb) =>
        ComposerIndex.ByVerb.GetValueOrDefault(verb)?.CliRoute;
}
