using SearchServer.Indexing;
using SearchServer.Llm;
using SearchServer.Search;

namespace SearchServer.Api;

/// <summary>
/// The search pipeline shared by REST and WebSocket:
/// (1) optional query expansion through the LLM, (2) keyword search in the index.
/// </summary>
public sealed class SearchPipeline(IndexManager indexes, SearchService search, QueryExpansionService expansion)
{
    public const double OriginalTermWeight = 1.0;
    public const double ExpandedTermWeight = 0.5;

    public IndexSnapshot RequireIndex() =>
        indexes.Current ?? throw new ApiException(409, "index_not_ready", "Index has not been built yet");

    public Task<QueryExpansion> ExpandAsync(string query, CancellationToken token) =>
        expansion.ExpandAsync(query, token);

    public QueryExpansion NoExpansion(string query) =>
        new(query, Tokenizer.DistinctTerms(query), Array.Empty<string>(), false, "disabled", 0);

    public SearchOutcome KeywordSearch(IndexSnapshot snapshot, QueryExpansion expansion, int topK)
    {
        var terms = new List<WeightedTerm>();
        terms.AddRange(expansion.OriginalTerms.Select(t => new WeightedTerm(t, OriginalTermWeight)));
        terms.AddRange(expansion.ExpandedTerms.Select(t => new WeightedTerm(t, ExpandedTermWeight)));
        return search.Search(snapshot, terms, topK);
    }

    public static string ValidateQuery(string? query, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ApiException(400, "invalid_query", "query must not be empty");
        }

        if (query.Length > maxLength)
        {
            throw new ApiException(400, "invalid_query", $"query is longer than {maxLength} characters");
        }

        return query.Trim();
    }
}

/// <summary>An error that is reported to the client as {"error": {"code", "message"}}.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;

    public string Code { get; } = code;
}
