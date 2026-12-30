using System.Collections;
using System.Diagnostics.CodeAnalysis;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>Every composer a Draft can be authored through by intent, keyed by its CLI verb.</summary>
    internal static IReadOnlyDictionary<string, IComposerDefinition> DraftComposers { get; } = new DraftComposerTable();

    /// <summary>Every verb a Draft can be composed through.</summary>
    public static IReadOnlyList<string> ComposerVerbs => _composerVerbs ??= DraftComposers.Keys.ToArray();

    private static IReadOnlyList<string>? _composerVerbs;

    /// <summary>What front ends need to offer each typed composer definition, in definition order.</summary>
    public static IReadOnlyList<ComposerDescriptor> ComposerDescriptors => ComposerCatalog.Descriptors;

    // Looking a verb up builds that definition alone; enumerating the table builds them all.
    private sealed class DraftComposerTable : IReadOnlyDictionary<string, IComposerDefinition>
    {
        private readonly Lazy<IReadOnlyDictionary<string, IComposerDefinition>> _every =
            new(() => ComposerRegistry.Build(ComposerDefinitions.All));

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out IComposerDefinition value)
        {
            value = ComposerDefinitions.Find(key);
            return value is not null;
        }

        public bool ContainsKey(string key) => ComposerDefinitions.Find(key) is not null;

        public IComposerDefinition this[string key] => ComposerDefinitions.Find(key) ??
            throw new KeyNotFoundException($"'{key}' is not a composing verb.");

        public IEnumerable<string> Keys => _every.Value.Keys;
        public IEnumerable<IComposerDefinition> Values => _every.Value.Values;
        public int Count => _every.Value.Count;
        public IEnumerator<KeyValuePair<string, IComposerDefinition>> GetEnumerator() => _every.Value.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
