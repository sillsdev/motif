namespace SIL.Motif.Contract.Query;

/// <summary>Parses the CLI's bounded selector syntax into the shared typed record.</summary>
public static class QueryConditionParser
{
    /// <summary>Parses one selector; its column and operator are checked when the query is evaluated.</summary>
    public static QueryCondition Parse(string expression)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        var end = 0;
        while (end < expression.Length && (char.IsLetterOrDigit(expression[end]) || expression[end] is '.' or '-' or '_' or ':')) end++;
        var col = expression[..end];
        var remainder = expression[end..].TrimStart();
        if (col.Length > 0 && (remainder.StartsWith(">=", StringComparison.Ordinal) || remainder.StartsWith("<=", StringComparison.Ordinal)))
            return Inclusive(col, remainder[0] == '<', remainder[2..].Trim());
        foreach (var (marker, op) in new[] { ("is ", "is"), ("in ", "in"), ("not ", "not"), ("has ", "has"),
                     ("=", "is"), ("~", "~"), ("<", "<"), (">", ">") })
        {
            if (col.Length == 0 || !remainder.StartsWith(marker, StringComparison.Ordinal)) continue;
            return new QueryCondition(col, op, remainder[marker.Length..].Trim());
        }
        throw new ArgumentException("A selector needs a column, operator and value.");
    }

    // <= n and >= n lower to < n+1 and > n-1, the only comparisons a selector has.
    private static QueryCondition Inclusive(string col, bool below, string value)
    {
        if (!long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ||
            (below ? number == long.MaxValue : number == long.MinValue))
            throw new ArgumentException("A <= or >= selector needs a whole number it can shift by one.");
        return new QueryCondition(col, below ? "<" : ">",
            (below ? number + 1 : number - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
