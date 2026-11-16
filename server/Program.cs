using System.Text.Json;
using SearchServer;
using SearchServer.Api;
using SearchServer.Indexing;
using SearchServer.Llm;
using SearchServer.Search;

var options = ServerOptions.FromEnvironment();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("SERVER_URLS") ?? "http://0.0.0.0:8080");

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<IndexManager>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<SearchPipeline>();
builder.Services.AddHttpClient<OllamaClient>();
builder.Services.AddSingleton<QueryExpansionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<QueryExpansionService>());
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonDefaults.Options.PropertyNamingPolicy;
});

var app = builder.Build();

// Uniform error format: {"error": {"code": "...", "message": "..."}}
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (ApiException ex)
    {
        context.Response.StatusCode = ex.Status;
        await context.Response.WriteAsJsonAsync(new { error = new { code = ex.Code, message = ex.Message } });
    }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        app.Logger.LogError(ex, "Unhandled error");
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new { error = new { code = "internal_error", message = ex.Message } });
    }
});

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapRestApi();
app.MapSearchWebSocket();

if (options.AutoIndex)
{
    // Build the index in the background so that /api/health is available immediately.
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var indexes = app.Services.GetRequiredService<IndexManager>();
        _ = Task.Run(async () =>
        {
            try
            {
                await indexes.BuildAsync(options.DataDirectory, options.EffectiveDefaultThreads, options.IndexSegments);
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning("Automatic index build skipped: {Message}", ex.Message);
            }
        });
    });
}

app.Logger.LogInformation(
    "Search server: data={Data} ollama={Url} model={Model} cpus={Cpus}",
    options.DataDirectory, options.OllamaUrl, options.OllamaModel, Environment.ProcessorCount);

app.Run();

namespace SearchServer
{
    public static class JsonDefaults
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };
    }

    public partial class Program;
}
