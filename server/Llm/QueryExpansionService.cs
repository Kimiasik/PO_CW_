using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using SearchServer.Indexing;

namespace SearchServer.Llm;

public sealed record QueryExpansion(
    string Original,
    IReadOnlyList<string> OriginalTerms,
    IReadOnlyList<string> ExpandedTerms,
    bool LlmUsed,
    string? FallbackReason,
    long TimeMs);

/// <summary>
/// Query expansion through Ollama.
///
/// Ollama processes one generation at a time, so concurrent requests are put
/// into a bounded FIFO queue (<see cref="Channel{T}"/>) that is drained by a
/// single consumer task. Each caller waits for its own job with a timeout; if
/// the queue is full, Ollama is down, the answer is invalid or the timeout
/// expires, the expansion falls back to the original terms only, so search
/// stays available even without the LLM.
/// </summary>
public sealed class QueryExpansionService : BackgroundService
{
    public const int MaxExpandedTerms = 8;

    private readonly OllamaClient _ollama;
    private readonly ServerOptions _options;
    private readonly ILogger<QueryExpansionService> _logger;
    private readonly Channel<ExpansionJob> _queue;
    private int _queued;

    public QueryExpansionService(OllamaClient ollama, ServerOptions options, ILogger<QueryExpansionService> logger)
    {
        _ollama = ollama;
        _options = options;
        _logger = logger;
        _queue = Channel.CreateBounded<ExpansionJob>(new BoundedChannelOptions(options.OllamaQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>Number of expansion requests waiting for (or being processed by) Ollama.</summary>
    public int QueueLength => Volatile.Read(ref _queued);

    public async Task<QueryExpansion> ExpandAsync(string query, CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        var originalTerms = Tokenizer.DistinctTerms(query);

        var job = new ExpansionJob(query);
        if (!_queue.Writer.TryWrite(job))
        {
            return Fallback("queue_full");
        }

        Interlocked.Increment(ref _queued);
        try
        {
            var raw = await job.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(_options.OllamaTimeoutMs), token);
            var expanded = ParseTerms(raw, originalTerms);
            return new QueryExpansion(query, originalTerms, expanded, true, expanded.Count == 0 ? "empty_answer" : null, sw.ElapsedMilliseconds);
        }
        catch (TimeoutException)
        {
            job.Abandon();
            return Fallback("timeout");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Fallback("cancelled");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning("Query expansion failed: {Message}", ex.Message);
            return Fallback("ollama_unavailable");
        }

        QueryExpansion Fallback(string reason) =>
            new(query, originalTerms, Array.Empty<string>(), false, reason, sw.ElapsedMilliseconds);
    }

    /// <summary>Single consumer: sends queued prompts to Ollama strictly one after another.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                if (job.IsAbandoned)
                {
                    continue; // the caller already gave up, do not waste LLM time
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(_options.OllamaTimeoutMs);
                var answer = await _ollama.GenerateJsonAsync(BuildPrompt(job.Query), cts.Token);
                job.Completion.TrySetResult(answer);
            }
            catch (Exception ex)
            {
                job.Completion.TrySetException(ex is OperationCanceledException
                    ? new TimeoutException("Ollama did not answer in time")
                    : ex);
            }
            finally
            {
                Interlocked.Decrement(ref _queued);
            }
        }
    }

    public static string BuildPrompt(string query) =>
        "You expand search queries for a full-text search engine over English movie reviews.\n" +
        "Return ONLY a JSON object of the form {\"keywords\": [...], \"synonyms\": [...]}.\n" +
        "keywords: up to 4 single English words closely related to the query topic.\n" +
        "synonyms: up to 4 single-word English synonyms of the query words.\n" +
        "Use lowercase words, no phrases, no explanations.\n" +
        $"Query: \"{query.Replace("\"", "'", StringComparison.Ordinal)}\"";

    /// <summary>
    /// Extracts terms from the model answer: all string values of the JSON
    /// object (any keys, nested arrays) are tokenized like documents; stop words,
    /// duplicates and the original query terms are removed.
    /// </summary>
    public static List<string> ParseTerms(string answer, IReadOnlyCollection<string> originalTerms)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(originalTerms, StringComparer.Ordinal);

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(answer) ? "{}" : answer);
        Collect(doc.RootElement);
        return result;

        void Collect(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Collect(property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item);
                    }

                    break;
                case JsonValueKind.String:
                    foreach (var term in Tokenizer.DistinctTerms(element.GetString() ?? string.Empty))
                    {
                        if (result.Count < MaxExpandedTerms && seen.Add(term))
                        {
                            result.Add(term);
                        }
                    }

                    break;
            }
        }
    }

    private sealed class ExpansionJob(string query)
    {
        private int _abandoned;

        public string Query { get; } = query;

        public TaskCompletionSource<string> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAbandoned => Volatile.Read(ref _abandoned) == 1;

        public void Abandon() => Volatile.Write(ref _abandoned, 1);
    }
}
