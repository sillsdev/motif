namespace SIL.Motif.Host;

/// <summary>
/// A value a test puts in place for one scope, visible only to the async flow that set it.
/// </summary>
/// <remarks>
/// A plain settable async-local leaks. A synchronous test body that sets one writes into the execution context of
/// whichever worker thread xUnit ran it on, and that thread runs the next collection's tests with the value still
/// there: a stale hook from one class fired in another and reopened a project whose scratch copy was already gone
/// (sillsdev/motif#800). <see cref="Set"/> returns the scope that puts the previous value back, so no hook outlives its test.
/// </remarks>
internal sealed class TestHook<T>
{
    private readonly AsyncLocal<T?> _value = new();

    /// <summary>The hook in force for this async flow, or <see langword="default"/> when none is.</summary>
    internal T? Value => _value.Value ?? _everywhere;

    private T? _everywhere;

    /// <summary>Puts <paramref name="value"/> in force for every flow without its own.</summary>
    /// <remarks>For a test assembly's initializer only (hygiene enforces it): in a test it would leak into every parallel test (#800).</remarks>
    internal void SetEverywhere(T value) => _everywhere = value;

    /// <summary>Puts <paramref name="value"/> in force until the returned scope is disposed, which restores the previous value.</summary>
    internal IDisposable Set(T? value)
    {
        var previous = _value.Value;
        _value.Value = value;
        return new Scope(_value, previous);
    }

    private sealed class Scope(AsyncLocal<T?> slot, T? previous) : IDisposable
    {
        public void Dispose() => slot.Value = previous;
    }
}
