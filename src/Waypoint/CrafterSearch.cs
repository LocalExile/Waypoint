namespace Waypoint;

/// <summary>
/// How the crafters' search boxes match: every word of the query must be found in the text, either as typed or with
/// characters left out ("xz" finds "xyz"). Letters typed must come in the same order, close together: the span they
/// cover in the text is at most the word's length plus half of it again (and one more for a short word), so a short word
/// does not match across a long mod text. Rows that hold the query as typed are listed first (<see cref="Rank"/>).
/// </summary>
static class CrafterSearch
{
    /// <summary>A single letter only matches as typed.</summary>
    const int MinFuzzyLength = 2;

    /// <summary>0 for text that holds the query as typed (such rows come first), 1 for one that only matches with skipped
    /// characters. Without a query every row ranks 0.</summary>
    public static int Rank(string query, params string[] fields) => query.Length == 0 || fields.Any(f => Exact(f, query)) ? 0 : 1;

    /// <summary>The word as typed, anywhere in the text (every word of the query).</summary>
    public static bool Exact(string source, string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(word => source.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every word of the query is in the text, as typed or with characters skipped.</summary>
    public static bool Matches(string source, string query)
    {
        foreach (string word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (!source.Contains(word, StringComparison.OrdinalIgnoreCase) && !Skipping(source, word)) return false;
        return true;
    }

    static bool Skipping(string source, string word)
    {
        if (word.Length < MinFuzzyLength) return false;
        int allowed = word.Length + Math.Max(1, word.Length / 2);
        for (int start = 0; start <= source.Length - word.Length; start++)
        {
            if (char.ToLowerInvariant(source[start]) != char.ToLowerInvariant(word[0])) continue;
            int at = start, matched = 1;
            while (matched < word.Length && ++at < source.Length && at - start < allowed)
                if (char.ToLowerInvariant(source[at]) == char.ToLowerInvariant(word[matched])) matched++;
            if (matched == word.Length) return true;
        }
        return false;
    }
}
