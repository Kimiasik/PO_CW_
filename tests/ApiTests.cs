using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace SearchServer.Tests;

/// <summary>
/// End-to-end tests of the REST API and the WebSocket pipeline on an in-memory
/// server. Ollama points to a closed port, so the LLM fallback path is exercised.
/// </summary>
public class ApiTests : IClassFixture<ApiTests.ServerFixture>
{
    private readonly ServerFixture _server;

    public ApiTests(ServerFixture server)
    {
        _server = server;
    }

    [Fact]
    public async Task HealthReportsOkAndOllamaDown()
    {
        var body = await _server.Client.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("ollama").GetBoolean());
    }

    [Fact]
    public async Task IndexThenSearchThenStats()
    {
        await _server.EnsureIndexAsync();

        var search = await _server.Client.PostAsJsonAsync("/api/search", new { query = "mutex", mode = "keyword" });
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var result = await search.Content.ReadFromJsonAsync<JsonElement>();
        var first = result.GetProperty("results")[0];
        Assert.Equal("known/mutex.txt", first.GetProperty("doc_id").GetString());
        Assert.True(first.GetProperty("score").GetDouble() > 0);
        Assert.True(result.TryGetProperty("time_ms", out _));

        var stats = await _server.Client.GetFromJsonAsync<JsonElement>("/api/stats");
        Assert.True(stats.GetProperty("documents").GetInt32() > 300);
        Assert.Equal(3, stats.GetProperty("threads_used").GetInt32());
    }

    [Theory]
    [InlineData("""{"query": "", "mode": "keyword"}""", 400, "invalid_query")]
    [InlineData("""{"query": "x", "mode": "fuzzy"}""", 400, "invalid_mode")]
    [InlineData("""not json""", 400, "invalid_json")]
    [InlineData("""{"query": 5}""", 400, "invalid_query")]
    public async Task SearchValidatesInput(string body, int status, string code)
    {
        await _server.EnsureIndexAsync();
        var response = await _server.Client.PostAsync("/api/search", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(status, (int)response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, error.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("""{"threads": 0}""", "invalid_threads")]
    [InlineData("""{"threads": 1000}""", "invalid_threads")]
    [InlineData("""{"threads": "four"}""", "invalid_threads")]
    [InlineData("""{"threads": 2, "segments": 3}""", "invalid_segments")]
    public async Task IndexValidatesThreads(string body, string code)
    {
        var response = await _server.Client.PostAsync("/api/index", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ExpandedModeFallsBackWhenOllamaIsDown()
    {
        await _server.EnsureIndexAsync();
        var response = await _server.Client.PostAsJsonAsync("/api/search", new { query = "parallel", mode = "expanded" });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(body.GetProperty("llm_used").GetBoolean());
        Assert.Equal(0, body.GetProperty("expanded_terms").GetArrayLength());
        Assert.Equal("known/parallel.txt", body.GetProperty("results")[0].GetProperty("doc_id").GetString());
    }

    [Fact]
    public async Task WebSocketStreamsStagesInOrder()
    {
        await _server.EnsureIndexAsync();
        var ws = await _server.Factory.Server.CreateWebSocketClient()
            .ConnectAsync(new Uri(_server.Factory.Server.BaseAddress, "/ws/search"), CancellationToken.None);

        await SendAsync(ws, """{"query": "parallel thread"}""");
        var stages = new List<JsonElement>();
        for (var i = 0; i < 3; i++)
        {
            stages.Add(await ReceiveAsync(ws));
        }

        Assert.Equal(["query_expansion", "keyword_search", "done"], stages.Select(s => s.GetProperty("stage").GetString()));
        Assert.Equal("parallel thread", stages[0].GetProperty("data").GetProperty("original").GetString());
        Assert.True(stages[0].GetProperty("data").TryGetProperty("expanded_terms", out _));
        Assert.True(stages[1].GetProperty("data").GetProperty("results").GetArrayLength() > 0);

        // The same connection serves the next query; invalid input yields an error stage.
        await SendAsync(ws, """{"query": ""}""");
        var error = await ReceiveAsync(ws);
        Assert.Equal("error", error.GetProperty("stage").GetString());
        Assert.Equal("invalid_query", error.GetProperty("data").GetProperty("code").GetString());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task ConcurrentClientsGetConsistentResults()
    {
        await _server.EnsureIndexAsync();
        var tasks = Enumerable.Range(0, 32).Select(async i =>
        {
            var q = i % 2 == 0 ? "mutex" : "parallel";
            var r = await _server.Client.PostAsJsonAsync("/api/search", new { query = q, mode = "keyword" });
            var body = await r.Content.ReadFromJsonAsync<JsonElement>();
            return (q, body.GetProperty("results")[0].GetProperty("doc_id").GetString());
        });

        foreach (var (q, doc) in await Task.WhenAll(tasks))
        {
            Assert.Equal($"known/{q}.txt", doc);
        }
    }

    private static Task SendAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> ReceiveAsync(WebSocket ws)
    {
        var buffer = new byte[1 << 16];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, CancellationToken.None);
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();
    }

    public sealed class ServerFixture : IDisposable
    {
        private readonly SemaphoreSlim _indexLock = new(1, 1);
        private bool _indexed;

        public ServerFixture()
        {
            Corpus = new TestCorpus();
            Environment.SetEnvironmentVariable("DATA_DIR", Corpus.Root);
            Environment.SetEnvironmentVariable("AUTO_INDEX", "false");
            Environment.SetEnvironmentVariable("OLLAMA_URL", "http://127.0.0.1:9");
            Environment.SetEnvironmentVariable("OLLAMA_TIMEOUT_MS", "2000");
            Factory = new WebApplicationFactory<Program>();
            Client = Factory.CreateClient();
        }

        public TestCorpus Corpus { get; }

        public WebApplicationFactory<Program> Factory { get; }

        public HttpClient Client { get; }

        public async Task EnsureIndexAsync()
        {
            await _indexLock.WaitAsync();
            try
            {
                if (!_indexed)
                {
                    var response = await Client.PostAsJsonAsync("/api/index", new { threads = 3 });
                    response.EnsureSuccessStatusCode();
                    _indexed = true;
                }
            }
            finally
            {
                _indexLock.Release();
            }
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
            Corpus.Dispose();
        }
    }
}
