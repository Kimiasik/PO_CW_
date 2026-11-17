using System.Buffers;
using System.Diagnostics;
using System.Text;
using SearchServer.Indexing;

namespace SearchServer.Search;

public sealed record WeightedTerm(string Term, double Weight);

public sealed record SearchHit(string DocId, double Score, string Snippet);

public sealed record SearchOutcome(IReadOnlyList<SearchHit> Results, long TimeMs);

/// <summary>
/// Ranked keyword search over an <see cref="IndexSnapshot"/> using Okapi BM25.
/// Query semantics is OR: a document matches if it contains at least one term.
/// Expanded terms take part with a lower weight than the user's own terms.
///
/// The service is stateless; each call works on the snapshot passed in, which is
/// immutable, so any number of requests can run in parallel without locks.
/// </summary>
public sealed class SearchService
{
    public const double K1 = 1.2;
    public const double B = 0.75;
    public const int SnippetRadius = 110;

    public SearchOutcome Search(IndexSnapshot snapshot, IReadOnlyList<WeightedTerm> terms, int topK)
    {
        var sw = Stopwatch.StartNew();
        var n = snapshot.DocumentCount;
        var scores = ArrayPool<double>.Shared.Rent(n);
        var touched = new List<int>();
        try
        {
            Array.Clear(scores, 0, n);
            var avgLength = Math.Max(snapshot.AverageDocumentLength, 1.0);

            foreach (var (term, weight) in terms)
            {
                var postings = snapshot.Index.GetPostings(term);
                if (postings is null || postings.Count == 0)
                {
                    continue;
                }

                var df = postings.Count;
                var idf = Math.Log(1 + ((n - df + 0.5) / (df + 0.5)));
                var docIds = postings.DocIds;
                var freqs = postings.Frequencies;
                for (var i = 0; i < docIds.Length; i++)
                {
                    var doc = docIds[i];
                    var tf = freqs[i];
                    var norm = K1 * (1 - B + (B * snapshot.DocumentLengths[doc] / avgLength));
                    if (scores[doc] == 0)
                    {
                        touched.Add(doc);
                    }

                    scores[doc] += weight * idf * (tf * (K1 + 1)) / (tf + norm);
                }
            }

            var top = SelectTop(scores, touched, topK);
            // Snippets prefer the user's own terms (highest weight) over LLM expansions.
            var maxWeight = terms.Count == 0 ? 0 : terms.Max(t => t.Weight);
            var primary = terms.Where(t => t.Weight >= maxWeight).Select(t => t.Term).ToArray();
            var secondary = terms.Where(t => t.Weight < maxWeight).Select(t => t.Term).ToArray();
            var results = top
                .Select(doc => new SearchHit(
                    snapshot.DocumentPaths[doc],
                    Math.Round(scores[doc], 4),
                    BuildSnippet(Path.Combine(snapshot.DataDirectory, snapshot.DocumentPaths[doc]), primary, secondary)))
                .ToList();

            return new SearchOutcome(results, sw.ElapsedMilliseconds);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(scores);
        }
    }

    /// <summary>Top-k by score (desc), ties broken by document id (asc) for determinism.</summary>
    private static List<int> SelectTop(double[] scores, List<int> candidates, int k)
    {
        var heap = new PriorityQueue<int, (double Score, int NegDoc)>();
        foreach (var doc in candidates)
        {
            var key = (scores[doc], -doc);
            if (heap.Count < k)
            {
                heap.Enqueue(doc, key);
            }
            else if (heap.TryPeek(out _, out var min) && key.CompareTo(min) > 0)
            {
                heap.DequeueEnqueue(doc, key);
            }
        }

        var result = new List<int>(heap.Count);
        while (heap.Count > 0)
        {
            result.Add(heap.Dequeue());
        }

        result.Reverse();
        return result;
    }

    /// <summary>
    /// Returns a fragment of the document around the first occurrence of any of
    /// the primary terms (whole-word, case-insensitive); if none occurs, around
    /// the first secondary term. HTML line breaks are removed.
    /// </summary>
    public static string BuildSnippet(string path, IReadOnlyList<string> terms, IReadOnlyList<string>? fallbackTerms = null)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return string.Empty;
        }

        var position = -1;
        var matchLength = 0;
        foreach (var term in terms)
        {
            var p = FindWord(text, term);
            if (p >= 0 && (position < 0 || p < position))
            {
                position = p;
                matchLength = term.Length;
            }
        }

        if (position < 0 && fallbackTerms is not null)
        {
            foreach (var term in fallbackTerms)
            {
                var p = FindWord(text, term);
                if (p >= 0 && (position < 0 || p < position))
                {
                    position = p;
                    matchLength = term.Length;
                }
            }
        }

        if (position < 0)
        {
            position = 0;
        }

        var from = Math.Max(0, position - SnippetRadius);
        var to = Math.Min(text.Length, position + matchLength + SnippetRadius);
        while (from > 0 && !char.IsWhiteSpace(text[from - 1]) && position - from < SnippetRadius + 20)
        {
            from--;
        }

        while (to < text.Length && !char.IsWhiteSpace(text[to]) && to - position < SnippetRadius + 20)
        {
            to++;
        }

        var sb = new StringBuilder();
        if (from > 0)
        {
            sb.Append('…');
        }

        sb.Append(Normalize(text.AsSpan(from, to - from)));
        if (to < text.Length)
        {
            sb.Append('…');
        }

        return sb.ToString();
    }

    private static int FindWord(string text, string term)
    {
        var start = 0;
        while (true)
        {
            var p = text.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
            if (p < 0)
            {
                return -1;
            }

            var before = p == 0 || !char.IsAsciiLetterOrDigit(text[p - 1]);
            var afterIndex = p + term.Length;
            var after = afterIndex >= text.Length || !char.IsAsciiLetterOrDigit(text[afterIndex]);
            if (before && after)
            {
                return p;
            }

            start = p + 1;
        }
    }

    private static string Normalize(ReadOnlySpan<char> fragment)
    {
        var s = fragment.ToString().Replace("<br />", " ", StringComparison.Ordinal);
        var sb = new StringBuilder(s.Length);
        var lastSpace = false;
        foreach (var c in s)
        {
            var space = char.IsWhiteSpace(c);
            if (space && lastSpace)
            {
                continue;
            }

            sb.Append(space ? ' ' : c);
            lastSpace = space;
        }

        return sb.ToString().Trim();
    }
}
