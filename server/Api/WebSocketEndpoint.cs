using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace SearchServer.Api;

/// <summary>
/// WebSocket /ws/search: for every {"query": "..."} message the server streams
/// one JSON message per pipeline stage:
///   {"stage":"query_expansion","data":{"original":...,"expanded_terms":[...]}}
///   {"stage":"keyword_search","data":{"results":[...],"time_ms":...}}
///   {"stage":"done"}
/// Errors are sent as {"stage":"error","data":{"code":...,"message":...}}.
/// Each connection is served by its own async loop, so clients are independent;
/// messages of one connection are processed in order.
/// </summary>
public static class WebSocketEndpoint
{
    private const int MaxMessageBytes = 64 * 1024;

    public static void MapSearchWebSocket(this WebApplication app)
    {
        app.Map("/ws/search", async (HttpContext context, SearchPipeline pipeline, ServerOptions options, ILoggerFactory loggers) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = new { code = "websocket_required", message = "Use a WebSocket connection" } });
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var logger = loggers.CreateLogger("WebSocket");
            try
            {
                await ServeAsync(socket, pipeline, options, context.RequestAborted);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                logger.LogDebug("WebSocket closed: {Message}", ex.Message);
            }
        });
    }

    private static async Task ServeAsync(WebSocket socket, SearchPipeline pipeline, ServerOptions options, CancellationToken token)
    {
        var buffer = new byte[8192];
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            var message = await ReceiveTextAsync(socket, buffer, token);
            if (message is null)
            {
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", token);
                }

                return;
            }

            try
            {
                await RunPipelineAsync(socket, message, pipeline, options, token);
            }
            catch (ApiException ex)
            {
                await SendAsync(socket, new { stage = "error", data = new { code = ex.Code, message = ex.Message } }, token);
            }
        }
    }

    private static async Task RunPipelineAsync(WebSocket socket, string message, SearchPipeline pipeline, ServerOptions options, CancellationToken token)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(message);
        }
        catch (JsonException)
        {
            throw new ApiException(400, "invalid_json", "Message is not valid JSON");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ApiException(400, "invalid_json", "Message must be a JSON object");
            }

            var query = SearchPipeline.ValidateQuery(RestEndpoints.OptionalString(doc, "query", "invalid_query"), options.MaxQueryLength);
            var topK = Math.Clamp(RestEndpoints.OptionalInt(doc, "top_k", "invalid_top_k") ?? options.DefaultTopK, 1, options.MaxTopK);
            var expand = !doc.RootElement.TryGetProperty("expand", out var e) || e.ValueKind != JsonValueKind.False;
            var snapshot = pipeline.RequireIndex();

            // Stage 1: query expansion (LLM)
            var expansion = expand ? await pipeline.ExpandAsync(query, token) : pipeline.NoExpansion(query);
            await SendAsync(socket, new
            {
                stage = "query_expansion",
                data = new
                {
                    original = expansion.Original,
                    original_terms = expansion.OriginalTerms,
                    expanded_terms = expansion.ExpandedTerms,
                    llm_used = expansion.LlmUsed,
                    fallback_reason = expansion.FallbackReason,
                    time_ms = expansion.TimeMs,
                },
            }, token);

            // Stage 2: keyword search in the inverted index
            var outcome = pipeline.KeywordSearch(snapshot, expansion, topK);
            await SendAsync(socket, new
            {
                stage = "keyword_search",
                data = new { results = outcome.Results, time_ms = outcome.TimeMs },
            }, token);

            // Stage 3: done
            await SendAsync(socket, new { stage = "done" }, token);
        }
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, byte[] buffer, CancellationToken token)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MaxMessageBytes)
            {
                await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", token);
                return null;
            }

            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }
    }

    private static Task SendAsync(WebSocket socket, object payload, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonDefaults.Options);
        return socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token);
    }
}
