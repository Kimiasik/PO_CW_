using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SearchServer.Llm;

// Ollama HTTP client
public sealed class OllamaClient
{
    private readonly HttpClient _http;

    public OllamaClient(HttpClient http, ServerOptions options)
    {
        _http = http;
        _http.BaseAddress = new Uri(options.OllamaUrl.TrimEnd('/') + "/");
        _http.Timeout = Timeout.InfiniteTimeSpan; // timeouts via tokens
        Model = options.OllamaModel;
    }

    public string Model { get; }

    // Ollama is up and the model is pulled
    public async Task<bool> IsAvailableAsync(CancellationToken token)
    {
        try
        {
            var tags = await _http.GetFromJsonAsync<TagsResponse>("api/tags", token);
            return tags?.Models?.Any(m => IsSameModel(m.Name, Model)) == true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return false;
        }
    }

    // Calls /api/generate
    public async Task<string> GenerateJsonAsync(string prompt, CancellationToken token)
    {
        var request = new GenerateRequest(Model, prompt, Stream: false, Format: "json", Think: false, new GenerateOptions(0.1, 120));
        using var response = await _http.PostAsJsonAsync("api/generate", request, token);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<GenerateResponse>(token);
        return body?.Response ?? string.Empty;
    }

    private static bool IsSameModel(string? available, string wanted)
    {
        if (available is null)
        {
            return false;
        }

        return available == wanted || (!wanted.Contains(':') && available == wanted + ":latest");
    }

    private sealed record TagsResponse([property: JsonPropertyName("models")] List<ModelInfo>? Models);

    private sealed record ModelInfo([property: JsonPropertyName("name")] string? Name);

    private sealed record GenerateRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("prompt")] string Prompt,
        [property: JsonPropertyName("stream")] bool Stream,
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("think")] bool Think,
        [property: JsonPropertyName("options")] GenerateOptions Options);

    private sealed record GenerateOptions(
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("num_predict")] int NumPredict);

    private sealed record GenerateResponse([property: JsonPropertyName("response")] string? Response);
}
