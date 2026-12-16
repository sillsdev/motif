namespace SIL.Motif.Help;

/// <summary>A Help page body that is read at most once, on first use, safely across threads.</summary>
internal sealed class PageSlot : IEquatable<PageSlot>
{
    private readonly Lazy<string?> _page;

    /// <summary>Holds a page that is already in hand.</summary>
    public PageSlot(string? page) => _page = new Lazy<string?>(page);

    /// <summary>Holds a page that is read from its resource the first time it is asked for.</summary>
    public PageSlot(Func<string?> read) => _page = new Lazy<string?>(read, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The page body, read on first use.</summary>
    public string? Value => _page.Value;

    /// <summary>Entries are equal when their page bodies are, so a read in progress never changes equality.</summary>
    public bool Equals(PageSlot? other) => other is not null && string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as PageSlot);

    /// <inheritdoc />
    public override int GetHashCode() => Value?.GetHashCode(StringComparison.Ordinal) ?? 0;

    /// <inheritdoc />
    public override string ToString() => Value ?? string.Empty;
}
