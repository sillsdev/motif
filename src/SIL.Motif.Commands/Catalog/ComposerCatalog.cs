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

    internal static bool DescriptorsLoaded => DescriptorsLazy.IsValueCreated;

    // The verbs besides the typed composers that stage a grammar change and so take --guide.
    private static readonly string[] GuideCitingVerbs =
        ["compose", "compose-batch", "add-set-gloss", "add-delete-lexeme-form", "promote-gloss", "import", "forms transduce"];

    // Not grammar, so never cited: these write or delete corpus text.
    internal static readonly string[] GuideExemptComposers = ["compose-author-text", "compose-delete-text"];

    /// <summary>Whether the command named <paramref name="name"/> stages a grammar change that can cite Guide sections.</summary>
    public static bool CitesGuideSections(string name) =>
        !GuideExemptComposers.Contains(name, StringComparer.Ordinal) &&
        (ComposerIndex.ByVerb.ContainsKey(name)
            || GuideCitingVerbs.Contains(name, StringComparer.Ordinal));

    /// <summary>The CLI command that routes <paramref name="verb"/> when it is not a CLI verb of its own; null otherwise.</summary>
    public static string? CliRouteOf(string verb) =>
        ComposerIndex.ByVerb.TryGetValue(verb, out var composer) ? composer.CliRoute : null;
}
