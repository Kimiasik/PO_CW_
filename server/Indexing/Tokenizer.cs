namespace SearchServer.Indexing;

// Lower-case ASCII tokenizer with stop words
public static class Tokenizer
{
    public const int MaxTermLength = 64;

    private static readonly HashSet<string> StopWordSet = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "but", "by", "br", "for", "from",
        "had", "has", "have", "he", "her", "his", "i", "if", "in", "into", "is", "it", "its",
        "me", "my", "of", "on", "or", "our", "she", "so", "than", "that", "the", "their",
        "them", "then", "there", "these", "they", "this", "to", "was", "we", "were", "what",
        "when", "which", "who", "will", "with", "you", "your", "s", "t", "do", "does", "did",
        "not", "no", "all", "can", "just", "about", "would", "out", "up", "one",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> StopWords =
        StopWordSet.GetAlternateLookup<ReadOnlySpan<char>>();

    public static bool IsStopWord(ReadOnlySpan<char> term) => StopWords.Contains(term);

    // Calls onTerm for every indexable term
    public static void Tokenize(ReadOnlySpan<char> text, TermCallback onTerm)
    {
        Span<char> buffer = stackalloc char[MaxTermLength];
        var length = 0;
        var overflow = false;

        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            if (char.IsAsciiLetterOrDigit(c))
            {
                if (length < MaxTermLength)
                {
                    buffer[length++] = char.ToLowerInvariant(c);
                }
                else
                {
                    overflow = true;
                }

                continue;
            }

            if (c == '\'' && length > 0 && i + 1 < text.Length && char.IsAsciiLetter(text[i + 1]))
            {
                continue; // don't -> dont
            }

            if (length > 1 && !overflow)
            {
                var term = buffer[..length];
                if (!IsStopWord(term))
                {
                    onTerm(term);
                }
            }

            length = 0;
            overflow = false;
        }
    }

    // Distinct terms in order
    public static List<string> DistinctTerms(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        Tokenize(text, term =>
        {
            var s = term.ToString();
            if (seen.Add(s))
            {
                result.Add(s);
            }
        });
        return result;
    }

    public delegate void TermCallback(ReadOnlySpan<char> term);
}
