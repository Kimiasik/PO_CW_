namespace SearchServer;

/// <summary>Configuration read from environment variables (see README for the full list).</summary>
public sealed class ServerOptions
{
    public string DataDirectory { get; init; } = "/data";

    public string OllamaUrl { get; init; } = "http://ollama:11434";

    public string OllamaModel { get; init; } = "qwen2.5:1.5b";

    public int OllamaTimeoutMs { get; init; } = 30_000;

    public int OllamaQueueCapacity { get; init; } = 64;

    /// <summary>Threads for the build at startup and when the request omits "threads"; 0 = CPU count.</summary>
    public int DefaultIndexThreads { get; init; }

    public int MaxIndexThreads { get; init; } = 64;

    public int IndexSegments { get; init; } = 64;

    public bool AutoIndex { get; init; } = true;

    public int DefaultTopK { get; init; } = 10;

    public int MaxTopK { get; init; } = 100;

    public int MaxQueryLength { get; init; } = 500;

    public int EffectiveDefaultThreads => DefaultIndexThreads > 0 ? DefaultIndexThreads : Environment.ProcessorCount;

    public static ServerOptions FromEnvironment()
    {
        return new ServerOptions
        {
            DataDirectory = Env("DATA_DIR", "/data"),
            OllamaUrl = Env("OLLAMA_URL", "http://ollama:11434"),
            OllamaModel = Env("OLLAMA_MODEL", "qwen2.5:1.5b"),
            OllamaTimeoutMs = EnvInt("OLLAMA_TIMEOUT_MS", 30_000, 100, 600_000),
            OllamaQueueCapacity = EnvInt("OLLAMA_QUEUE_CAPACITY", 64, 1, 10_000),
            DefaultIndexThreads = EnvInt("DEFAULT_INDEX_THREADS", 0, 0, 1024),
            MaxIndexThreads = EnvInt("MAX_INDEX_THREADS", 64, 1, 1024),
            IndexSegments = EnvInt("INDEX_SEGMENTS", 64, 1, 65_536),
            AutoIndex = Env("AUTO_INDEX", "true").Equals("true", StringComparison.OrdinalIgnoreCase),
            DefaultTopK = EnvInt("SEARCH_TOP_K", 10, 1, 1000),
            MaxQueryLength = EnvInt("MAX_QUERY_LENGTH", 500, 1, 100_000),
        };
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

    private static int EnvInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"Environment variable {name}='{raw}' must be an integer in [{min}, {max}]");
        }

        return value;
    }
}
