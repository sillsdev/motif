namespace SIL.Motif.Contract;

/// <summary>What was worked out from documents read lately, so that a command reading one again does not repeat it.</summary>
public sealed class RecentDocuments
{
    private const long ByteLimit = 64L * 1024 * 1024;
    private const int CountLimit = 8;

    internal static readonly RecentDocuments Shared = new(ByteLimit, CountLimit);

    private readonly LinkedList<(string Text, object Value)> _newestFirst = new();
    private readonly long _byteLimit;
    private readonly int _countLimit;

    internal RecentDocuments(long byteLimit, int countLimit)
    {
        _byteLimit = byteLimit;
        _countLimit = countLimit;
    }

    /// <summary>Lets go of every kept document; called when a command ends.</summary>
    public static void ReleaseAll() => Shared.Clear();

    /// <summary>The bytes of the texts held now.</summary>
    internal long HeldBytes { get; private set; }

    internal T? Find<T>(string text) where T : class
    {
        lock (_newestFirst)
        {
            foreach (var (kept, value) in _newestFirst)
                if (value is T found && string.Equals(kept, text, StringComparison.Ordinal)) return found;
            return null;
        }
    }

    // A document over the limit is left to its caller; otherwise the oldest entries make room.
    internal void Keep(string text, object value, bool onlyOfItsType = false)
    {
        if (Size(text) > _byteLimit) return;
        lock (_newestFirst)
        {
            if (onlyOfItsType) Drop(value.GetType());
            _newestFirst.AddFirst((text, value));
            HeldBytes += Size(text);
            while (HeldBytes > _byteLimit || _newestFirst.Count > _countLimit)
            {
                HeldBytes -= Size(_newestFirst.Last!.Value.Text);
                _newestFirst.RemoveLast();
            }
        }
    }

    internal void Clear()
    {
        lock (_newestFirst)
        {
            _newestFirst.Clear();
            HeldBytes = 0;
        }
    }

    private void Drop(Type type)
    {
        for (var node = _newestFirst.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Value.GetType() == type)
            {
                HeldBytes -= Size(node.Value.Text);
                _newestFirst.Remove(node);
            }
            node = next;
        }
    }

    private static long Size(string text) => (long)text.Length * sizeof(char);
}
