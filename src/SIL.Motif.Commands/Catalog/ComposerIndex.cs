using SIL.Motif.Contract.Commands;

namespace SIL.Motif.Commands.Catalog;

/// <summary>What the catalog, help and the CLI verb switch read about a composer without building its definition.</summary>
internal sealed record ComposerMetadata(
    string Verb, string Composer, CommandSurface Surface, AgentClass Agent, bool AgentTool, string? CliRoute, string? CliUsage)
{
    /// <summary>Whether the verb is also a typed CLI command.</summary>
    public bool CliVerb => CliRoute is null;
}

internal static partial class ComposerIndex
{
    private static IReadOnlyDictionary<string, ComposerMetadata>? _byVerb;

    internal static IReadOnlyDictionary<string, ComposerMetadata> ByVerb =>
        _byVerb ??= All.ToDictionary(composer => composer.Verb, StringComparer.Ordinal);
}
