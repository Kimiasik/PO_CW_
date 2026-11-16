namespace SearchServer.Indexing;

/// <summary>Immutable result of one successful index build.</summary>
public sealed class IndexSnapshot
{
    public IndexSnapshot(
        ConcurrentInvertedIndex index,
        string dataDirectory,
        string[] documentPaths,
        int[] documentLengths,
        long totalBytes,
        IndexBuildStats stats)
    {
        Index = index;
        DataDirectory = dataDirectory;
        DocumentPaths = documentPaths;
        DocumentLengths = documentLengths;
        TotalBytes = totalBytes;
        Stats = stats;

        long totalTerms = 0;
        foreach (var length in documentLengths)
        {
            totalTerms += length;
        }

        AverageDocumentLength = documentLengths.Length == 0 ? 0 : (double)totalTerms / documentLengths.Length;
    }

    public ConcurrentInvertedIndex Index { get; }

    public string DataDirectory { get; }

    /// <summary>Document id -> path relative to <see cref="DataDirectory"/> (used as doc_id in the API).</summary>
    public string[] DocumentPaths { get; }

    /// <summary>Document id -> number of indexed terms.</summary>
    public int[] DocumentLengths { get; }

    public long TotalBytes { get; }

    public double AverageDocumentLength { get; }

    public int DocumentCount => DocumentPaths.Length;

    public IndexBuildStats Stats { get; }
}

public sealed record IndexBuildStats(
    int Threads,
    int Segments,
    long TimeMs,
    long ListFilesMs,
    long IndexingMs,
    long FreezeMs,
    int Terms,
    long Postings);
