using System.Diagnostics;
using System.Text.Json;
using SearchServer.Indexing;
using SearchServer.Llm;

namespace SearchServer.Api;

public static class RestEndpoints
{
    public static void MapRestApi(this WebApplication app)
    {
        app.MapGet("/api/health", Health);
        app.MapPost("/api/index", BuildIndex);
        app.MapPost("/api/search", Search);
        app.MapGet("/api/stats", Stats);
    }

    private static async Task<IResult> Health(OllamaClient ollama, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        var available = await ollama.IsAvailableAsync(cts.Token);
        return Results.Ok(new { status = "ok", ollama = available });
    }

    private static async Task<IResult> BuildIndex(HttpRequest request, IndexManager indexes, ServerOptions options)
    {
        using var body = await ReadJsonAsync(request, allowEmpty: true);
        var threads = OptionalInt(body, "threads", "invalid_threads") ?? options.EffectiveDefaultThreads;
        var segments = OptionalInt(body, "segments", "invalid_segments") ?? options.IndexSegments;

        if (threads < 1 || threads > options.MaxIndexThreads)
        {
            throw new ApiException(400, "invalid_threads", $"threads must be in [1, {options.MaxIndexThreads}]");
        }

        if (segments < 1 || segments > 65_536 || (segments & (segments - 1)) != 0)
        {
            throw new ApiException(400, "invalid_segments", "segments must be a power of two in [1, 65536]");
        }

        if (!Directory.Exists(options.DataDirectory))
        {
            throw new ApiException(500, "dataset_unavailable", $"Dataset directory '{options.DataDirectory}' does not exist");
        }

        try
        {
            var snapshot = await indexes.BuildAsync(options.DataDirectory, threads, segments);
            var s = snapshot.Stats;
            return Results.Ok(new
            {
                status = "ok",
                documents_indexed = snapshot.DocumentCount,
                time_ms = s.TimeMs,
                threads = s.Threads,
                segments = s.Segments,
                terms = s.Terms,
                phases_ms = new { list_files = s.ListFilesMs, indexing = s.IndexingMs, freeze = s.FreezeMs },
            });
        }
        catch (BuildInProgressException)
        {
            throw new ApiException(409, "index_build_in_progress", "Index build is already in progress");
        }
    }

    private static async Task<IResult> Search(HttpRequest request, SearchPipeline pipeline, ServerOptions options, CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        using var body = await ReadJsonAsync(request, allowEmpty: false);
        var query = SearchPipeline.ValidateQuery(OptionalString(body, "query", "invalid_query"), options.MaxQueryLength);
        var mode = OptionalString(body, "mode", "invalid_mode") ?? "keyword";
        var topK = OptionalInt(body, "top_k", "invalid_top_k") ?? options.DefaultTopK;
        if (topK < 1 || topK > options.MaxTopK)
        {
            throw new ApiException(400, "invalid_top_k", $"top_k must be in [1, {options.MaxTopK}]");
        }

        var snapshot = pipeline.RequireIndex();
        QueryExpansion expansion = mode switch
        {
            "keyword" => pipeline.NoExpansion(query),
            "expanded" => await pipeline.ExpandAsync(query, token),
            _ => throw new ApiException(400, "invalid_mode", "mode must be 'keyword' or 'expanded'"),
        };

        var outcome = pipeline.KeywordSearch(snapshot, expansion, topK);
        if (mode == "keyword")
        {
            return Results.Ok(new { results = outcome.Results, time_ms = sw.ElapsedMilliseconds });
        }

        return Results.Ok(new
        {
            results = outcome.Results,
            time_ms = sw.ElapsedMilliseconds,
            expanded_terms = expansion.ExpandedTerms,
            llm_used = expansion.LlmUsed,
        });
    }

    private static IResult Stats(IndexManager indexes, QueryExpansionService expansion)
    {
        var snapshot = indexes.Current;
        return Results.Ok(new
        {
            documents = snapshot?.DocumentCount ?? 0,
            index_build_time_ms = snapshot?.Stats.TimeMs ?? 0,
            threads_used = snapshot?.Stats.Threads ?? 0,
            state = indexes.State.ToString().ToLowerInvariant(),
            segments = snapshot?.Stats.Segments ?? 0,
            terms = snapshot?.Stats.Terms ?? 0,
            postings = snapshot?.Stats.Postings ?? 0,
            dataset_chars = snapshot?.TotalBytes ?? 0,
            avg_document_length = Math.Round(snapshot?.AverageDocumentLength ?? 0, 1),
            llm_queue_length = expansion.QueueLength,
        });
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpRequest request, bool allowEmpty)
    {
        using var reader = new StreamReader(request.Body);
        var text = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            return allowEmpty
                ? JsonDocument.Parse("{}")
                : throw new ApiException(400, "invalid_json", "Request body must be a JSON object");
        }

        try
        {
            var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new ApiException(400, "invalid_json", "Request body must be a JSON object");
            }

            return doc;
        }
        catch (JsonException)
        {
            throw new ApiException(400, "invalid_json", "Request body is not valid JSON");
        }
    }

    internal static int? OptionalInt(JsonDocument doc, string name, string errorCode)
    {
        if (!doc.RootElement.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
        {
            throw new ApiException(400, errorCode, $"{name} must be an integer");
        }

        return result;
    }

    internal static string? OptionalString(JsonDocument doc, string name, string errorCode)
    {
        if (!doc.RootElement.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new ApiException(400, errorCode, $"{name} must be a string");
        }

        return value.GetString();
    }
}
