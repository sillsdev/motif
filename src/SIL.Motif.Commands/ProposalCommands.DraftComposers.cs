using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>Every composer a Draft can be authored through by intent, keyed by its CLI verb.</summary>
    internal static IReadOnlyDictionary<string, IComposerDefinition> DraftComposers { get; } =
        ComposerRegistry.Build(ComposerDefinitions.All);

    /// <summary>Every verb a Draft can be composed through.</summary>
    public static IReadOnlyList<string> ComposerVerbs { get; } = DraftComposers.Keys.ToArray();

    /// <summary>What front ends need to offer each typed composer definition, in definition order.</summary>
    public static IReadOnlyList<ComposerDescriptor> ComposerDescriptors => ComposerCatalog.Descriptors;
}
