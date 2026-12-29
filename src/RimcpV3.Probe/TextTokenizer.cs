using System.Text.RegularExpressions;

namespace RimcpV3.Probe;

/// <summary>
/// Small code-aware tokenizer. SQLite's unicode61 tokenizer does not split
/// camelCase, so indexed text is expanded before insertion and query text is
/// expanded the same way. This is intentionally simple for the phase-1 probe.
/// </summary>
public static class TextTokenizer
{
    private static readonly Regex CamelBoundary = new(
        @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Word = new(
        @"[A-Za-z0-9_]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string ExpandForIndex(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        string expanded = CamelBoundary.Replace(text, " ");
        expanded = expanded.Replace('_', ' ');
        return expanded.ToLowerInvariant();
    }

    /// <summary>Return distinct lowercase tokens used in an FTS5 MATCH expression.</summary>
    public static IReadOnlyList<string> QueryTokens(string query)
    {
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Word.Matches(query ?? string.Empty))
        {
            string raw = match.Value;
            foreach (string part in ExpandForIndex(raw).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seen.Add(part)) tokens.Add(part);
            }

            // Keep the original identifier as a token too. It lets an exact
            // stem match work even when the user typed a mixed-case name.
            string lower = raw.ToLowerInvariant();
            if (seen.Add(lower)) tokens.Add(lower);
        }

        if (tokens.Any(t => t.Length >= 2))
            tokens.RemoveAll(t => t.Length < 2);

        return tokens.Take(48).ToList();
    }

    public static string BuildMatchExpression(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0) return string.Empty;
        return string.Join(" OR ", tokens.Select(t => "\"" + t.Replace("\"", string.Empty) + "\""));
    }

    /// <summary>
    /// Tokens for the source-body channel. Indexed bodies have camelCase and
    /// underscores expanded, so this deliberately omits the unexpanded full
    /// identifier (which would never exist as a token in an expanded body).
    /// </summary>
    public static IReadOnlyList<string> BodyQueryTokens(string query)
    {
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Word.Matches(query ?? string.Empty))
        {
            foreach (string part in ExpandForIndex(m.Value).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                if (seen.Add(part)) tokens.Add(part);
        }
        if (tokens.Any(t => t.Length >= 2)) tokens.RemoveAll(t => t.Length < 2);
        return tokens.Take(16).ToList();
    }

    public static string BuildAndExpression(IReadOnlyList<string> tokens)
        => string.Join(" AND ", tokens.Select(t => "\"" + t.Replace("\"", string.Empty) + "\""));
}
