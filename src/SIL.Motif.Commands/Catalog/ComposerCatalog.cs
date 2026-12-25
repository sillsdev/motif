namespace SIL.Motif.Commands.Catalog;

/// <summary>
/// Metadata for composers and Guide citations that CLI help and <see cref="CommandCatalog"/> read without
/// initializing <see cref="ProposalCommands"/> or registering operation handlers.
/// </summary>
public static class ComposerCatalog
{
    /// <summary>What front ends need to offer each typed composer definition, in definition order.</summary>
    public static IReadOnlyList<ComposerDescriptor> Descriptors { get; } =
        ComposerDefinitions.All.Select(definition => new ComposerDescriptor(definition)).ToArray();

    // The verbs besides the typed composers that stage a grammar change and so take --guide.
    private static readonly string[] GuideCitingVerbs =
        ["compose", "compose-batch", "add-set-gloss", "add-delete-lexeme-form", "promote-gloss", "import", "forms transduce"];

    // Not grammar, so never cited: compose-author-text writes corpus text.
    internal static readonly string[] GuideExemptComposers = ["compose-author-text"];

    // Verbs from ProposalCommands.LegacyComposers(), mirrored so citations avoid its static initializer.
    internal static readonly string[] LegacyComposerVerbs =
    [
        "compose-author-lexeme-form",
        "compose-author-feature-structure",
        "compose-author-phoneme",
        "compose-author-natural-class",
        "compose-edit-natural-class",
        "compose-relink-natural-class",
        "compose-author-environment",
        "compose-author-phonological-rule",
        "compose-author-metathesis-rule",
        "compose-author-part-of-speech",
        "compose-author-lexical-entry",
        "compose-author-inflection-feature",
        "compose-author-inflection-class",
        "compose-author-stem-name",
        "compose-author-alternate-form",
        "compose-author-affix-slot",
        "compose-author-affix-template",
        "compose-edit-adhoc-prohibition",
        "compose-edit-affix-slot",
        "compose-edit-affix-template",
        "compose-edit-inflectional-affix",
        "compose-edit-allomorph-condition",
        "order-allomorphs",
        "compose-author-text",
        "compose-edit-analysis-decision",
    ];

    private static readonly HashSet<string> TypedComposerVerbs =
        new(Descriptors.Select(descriptor => descriptor.Verb), StringComparer.Ordinal);

    /// <summary>Whether the command named <paramref name="name"/> stages a grammar change that can cite Guide sections.</summary>
    public static bool CitesGuideSections(string name) =>
        !GuideExemptComposers.Contains(name, StringComparer.Ordinal) &&
        (TypedComposerVerbs.Contains(name)
            || LegacyComposerVerbs.Contains(name, StringComparer.Ordinal)
            || GuideCitingVerbs.Contains(name, StringComparer.Ordinal));
}
