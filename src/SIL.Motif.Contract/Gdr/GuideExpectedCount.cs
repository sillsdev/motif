using System.Globalization;

namespace SIL.Motif.Contract.Gdr;

/// <summary>
/// The count bound a <c>motif-query</c> block's <c>expect</c> key declares: <c>none</c>, a number (<c>127</c> or <c>exactly 127</c>), an inclusive
/// range (<c>100..150</c>), or a bound (<c>at least 1</c>, <c>at most 5</c>, <c>&gt;=1</c>, <c>&gt;1</c>, <c>&lt;=5</c>, <c>&lt;5</c>). The count is the block's row count, as the check reports it.
/// </summary>
public sealed record GuideExpectedCount(long? Min, long? Max, string Text)
{
    /// <summary>True when <paramref name="count"/> lies inside the expectation.</summary>
    public bool Contains(long count) => (Min is null || count >= Min) && (Max is null || count <= Max);

    /// <inheritdoc/>
    public override string ToString() => Text;

    /// <summary>Reads an <c>expect</c> value; false for anything that is not one of the forms above.</summary>
    public static bool TryParse(string text, out GuideExpectedCount? expected)
    {
        expected = null;
        text = text.Trim();
        if (text.Length == 0) return false;
        var words = text.ToLowerInvariant().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words is ["none"])
        {
            expected = new GuideExpectedCount(0, 0, "none");
            return true;
        }
        if (words is ["exactly", var exactly])
        {
            if (!Number(exactly, out var only)) return false;
            expected = new GuideExpectedCount(only, only, string.Join(' ', words));
            return true;
        }
        if (words is ["at", "least", var least])
        {
            if (!Number(least, out var low)) return false;
            expected = new GuideExpectedCount(low, null, string.Join(' ', words));
            return true;
        }
        if (words is ["at", "most", var most])
        {
            if (!Number(most, out var high)) return false;
            expected = new GuideExpectedCount(null, high, string.Join(' ', words));
            return true;
        }
        if (text.Contains("..", StringComparison.Ordinal))
        {
            var parts = text.Split("..");
            if (parts.Length != 2 || !Number(parts[0], out var first) || !Number(parts[1], out var last) || first > last) return false;
            expected = new GuideExpectedCount(first, last, text);
            return true;
        }
        foreach (var (op, lower) in new[] { (">=", true), ("<=", false), (">", true), ("<", false) })
        {
            if (!text.StartsWith(op, StringComparison.Ordinal)) continue;
            if (!Number(text[op.Length..], out var bound)) return false;
            var exclusive = op.Length == 1;
            if (lower) expected = new GuideExpectedCount(exclusive ? bound + 1 : bound, null, text);
            else
            {
                if (exclusive && bound == 0) return false;
                expected = new GuideExpectedCount(null, exclusive ? bound - 1 : bound, text);
            }
            return true;
        }
        if (!Number(text, out var exact)) return false;
        expected = new GuideExpectedCount(exact, exact, text);
        return true;
    }

    /// <summary>Whether the bound only limits the count from above (<c>none</c>, <c>at most</c>, <c>&lt;</c>, <c>&lt;=</c>), so an incomplete parse cannot show it holds.</summary>
    public bool IsUpperOnly => Max is not null && (Min is null || Min == 0);

    private static bool Number(string text, out long value) =>
        long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
